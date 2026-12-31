using System.Buffers.Binary;
using System.Text;

namespace WAR.Core;

/// <summary>
/// Strict, bounds-checked parser for Android Binary XML (AXML) and minimal
/// resources.arsc string lookup so APK metadata is extracted locally without
/// invoking external binaries or executing untrusted APK code.
/// </summary>
public static class AxmlParser
{
    private const ushort ChunkNull        = 0x0000;
    private const ushort ChunkStringPool  = 0x0001;
    private const ushort ChunkTable       = 0x0002;
    private const ushort ChunkXml         = 0x0003;
    private const ushort ChunkStartElem   = 0x0102;
    private const ushort ChunkEndElem     = 0x0103;
    private const ushort ChunkResourceMap = 0x0180;
    private const ushort ChunkTablePkg    = 0x0200;
    private const ushort ChunkTableType   = 0x0201;

    private const byte TypeNull       = 0x00;
    private const byte TypeReference  = 0x01;
    private const byte TypeString     = 0x03;
    private const byte TypeIntDec     = 0x10;
    private const byte TypeIntHex     = 0x11;
    private const byte TypeIntBoolean = 0x12;

    public sealed class ManifestInfo
    {
        public string PackageName { get; set; } = string.Empty;
        public string VersionName { get; set; } = string.Empty;
        public long VersionCode { get; set; }
        public int? MinSdkVersion { get; set; }
        public int? TargetSdkVersion { get; set; }
        public string? AppLabelRaw { get; set; }
        public uint? AppLabelResId { get; set; }
        public uint? AppIconResId { get; set; }
        public string? AppIconRaw { get; set; }
        public bool IsDebuggable { get; set; }
        public bool IsSplitRequired { get; set; }
        public string? SplitName { get; set; }
        public string? RequiredSplitTypes { get; set; }
        public string? LaunchActivity { get; set; }
        public int? RequiredGlEsVersion { get; set; }
        public List<string> Permissions { get; } = [];
        public List<string> RequiredFeatures { get; } = [];
        public List<string> UsesLibraries { get; } = [];
        public List<string> MetaDataKeys { get; } = [];
    }

    public sealed class ArscLookup
    {
        private readonly Dictionary<uint, List<string>> _strings = [];

        public string? GetString(uint resId) =>
            _strings.TryGetValue(resId, out var list) && list.Count > 0 ? list[0] : null;

        public IReadOnlyList<string> GetAllStrings(uint resId) =>
            _strings.TryGetValue(resId, out var list) ? list : [];

        internal void Add(uint resId, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            if (!_strings.TryGetValue(resId, out var list))
            {
                list = [];
                _strings[resId] = list;
            }
            if (!list.Contains(value, StringComparer.Ordinal))
            {
                list.Add(value);
            }
        }
    }

    /// <summary>
    /// Extracts referenced @0x7f... resource IDs from a compiled adaptive-icon or bitmap XML drawable.
    /// </summary>
    public static List<uint> ParseDrawableXmlReferences(ReadOnlySpan<byte> data)
    {
        var refs = new List<uint>();
        if (data.Length < 8) return refs;
        if (ReadU16(data, 0) != ChunkXml) return refs;

        var fileHeaderSize = ReadU16(data, 2);
        var fileSize = ReadU32(data, 4);
        if (fileHeaderSize < 8 || fileSize > (uint)data.Length) return refs;

        string[] strings = [];
        int offset = fileHeaderSize;
        var end = (int)fileSize;
        while (offset + 8 <= end)
        {
            var chunkType = ReadU16(data, offset);
            var hdrSize = ReadU16(data, offset + 2);
            var chunkSize = ReadU32(data, offset + 4);
            if (hdrSize < 8 || chunkSize < hdrSize || offset + chunkSize > (long)end) break;

            var chunkSpan = data.Slice(offset, (int)chunkSize);
            if (chunkType == ChunkStringPool)
            {
                strings = ParseStringPool(chunkSpan);
            }
            else if (chunkType == ChunkStartElem && chunkSize >= 36)
            {
                var elemName = GetPoolString(strings, ReadU32(chunkSpan, 20));
                var attrStart = ReadU16(chunkSpan, 24);
                var attrSize = ReadU16(chunkSpan, 26);
                var attrCount = ReadU16(chunkSpan, 28);
                var attrs = ReadAttributes(chunkSpan, 16 + attrStart, attrSize, attrCount, strings);

                if (elemName is "foreground" or "bitmap" or "item" or "background")
                {
                    foreach (var a in attrs)
                    {
                        if ((a.Name is "drawable" or "src") && a.ValueType == TypeReference && a.IntValue.HasValue)
                        {
                            var id = (uint)a.IntValue.Value;
                            // Prioritize foreground before background.
                            if (elemName == "foreground") refs.Insert(0, id);
                            else if (!refs.Contains(id)) refs.Add(id);
                        }
                    }
                }
            }
            offset += (int)chunkSize;
        }
        return refs;
    }

    public static ManifestInfo ParseManifest(ReadOnlySpan<byte> data)
    {
        var result = new ManifestInfo();
        if (data.Length < 8)
            throw new InvalidDataException("AndroidManifest.xml is too short.");

        var fileType = ReadU16(data, 0);
        var fileHeaderSize = ReadU16(data, 2);
        var fileSize = ReadU32(data, 4);
        if (fileType != ChunkXml || fileHeaderSize < 8 || fileSize > (uint)data.Length)
            throw new InvalidDataException("AndroidManifest.xml is not valid Android binary XML (AXML).");

        string[] strings = [];
        int offset = fileHeaderSize;
        var end = (int)fileSize;

        string? currentActivity = null;
        string? currentActivityLabel = null;
        bool inActivity = false;
        bool inIntentFilter = false;
        bool hasMainAction = false;
        bool hasLauncherCategory = false;

        // Track alias targetActivity as fallback if app uses <activity-alias>.
        string? currentAliasTarget = null;
        bool inAlias = false;

        while (offset + 8 <= end)
        {
            var chunkType = ReadU16(data, offset);
            var hdrSize = ReadU16(data, offset + 2);
            var chunkSize = ReadU32(data, offset + 4);
            if (hdrSize < 8 || chunkSize < hdrSize || offset + chunkSize > (long)end)
                break;

            var chunkSpan = data.Slice(offset, (int)chunkSize);
            if (chunkType == ChunkStringPool)
            {
                strings = ParseStringPool(chunkSpan);
            }
            else if (chunkType == ChunkResourceMap)
            {
                // Optional resource ID mapping chunk; values are resolved by name when present.
            }
            else if (chunkType == ChunkStartElem && chunkSize >= 36)
            {
                var elemNameIdx = ReadU32(chunkSpan, 20);
                var attrStart = ReadU16(chunkSpan, 24);
                var attrSize = ReadU16(chunkSpan, 26);
                var attrCount = ReadU16(chunkSpan, 28);
                var elemName = GetPoolString(strings, elemNameIdx);
                var attrs = ReadAttributes(chunkSpan, 16 + attrStart, attrSize, attrCount, strings);

                if (elemName == "manifest")
                {
                    foreach (var a in attrs)
                    {
                        switch (a.Name)
                        {
                            case "package":
                                result.PackageName = a.StringValue ?? string.Empty;
                                break;
                            case "versionName":
                                result.VersionName = a.StringValue ?? a.RawValue ?? string.Empty;
                                break;
                            case "versionCode":
                                result.VersionCode = a.IntValue ?? result.VersionCode;
                                break;
                            case "versionCodeMajor":
                                if (a.IntValue.HasValue)
                                    result.VersionCode = (a.IntValue.Value << 32) | (result.VersionCode & 0xFFFFFFFFL);
                                break;
                            case "split":
                                if (!string.IsNullOrWhiteSpace(a.StringValue))
                                    result.SplitName = a.StringValue;
                                break;
                            case "isSplitRequired":
                                if (a.IntValue.HasValue && a.IntValue.Value != 0)
                                    result.IsSplitRequired = true;
                                break;
                            case "requiredSplitTypes":
                                if (!string.IsNullOrWhiteSpace(a.StringValue))
                                {
                                    result.RequiredSplitTypes = a.StringValue;
                                    result.IsSplitRequired = true;
                                }
                                break;
                        }
                    }
                }
                else if (elemName == "uses-sdk")
                {
                    foreach (var a in attrs)
                    {
                        if (a.Name == "minSdkVersion" && a.IntValue.HasValue)
                            result.MinSdkVersion = (int)a.IntValue.Value;
                        else if (a.Name == "targetSdkVersion" && a.IntValue.HasValue)
                            result.TargetSdkVersion = (int)a.IntValue.Value;
                    }
                }
                else if (elemName == "uses-permission" || elemName == "uses-permission-sdk-23")
                {
                    var perm = attrs.FirstOrDefault(a => a.Name == "name")?.StringValue;
                    if (!string.IsNullOrEmpty(perm) && !result.Permissions.Contains(perm))
                        result.Permissions.Add(perm);
                }
                else if (elemName == "application")
                {
                    foreach (var a in attrs)
                    {
                        switch (a.Name)
                        {
                            case "label":
                                if (a.ValueType == TypeReference && a.IntValue.HasValue)
                                    result.AppLabelResId = (uint)a.IntValue.Value;
                                else if (!string.IsNullOrEmpty(a.StringValue))
                                    result.AppLabelRaw = a.StringValue;
                                break;
                            case "icon":
                                if (a.ValueType == TypeReference && a.IntValue.HasValue)
                                    result.AppIconResId = (uint)a.IntValue.Value;
                                else if (!string.IsNullOrEmpty(a.StringValue))
                                    result.AppIconRaw = a.StringValue;
                                break;
                            case "debuggable":
                                result.IsDebuggable = a.IntValue.HasValue && a.IntValue.Value != 0;
                                break;
                        }
                    }
                }
                else if (elemName == "uses-feature")
                {
                    var featName = attrs.FirstOrDefault(a => a.Name == "name")?.StringValue;
                    var glEs = attrs.FirstOrDefault(a => a.Name == "glEsVersion");
                    var reqAttr = attrs.FirstOrDefault(a => a.Name == "required");
                    bool isRequired = reqAttr is null || !reqAttr.IntValue.HasValue || reqAttr.IntValue.Value != 0;

                    if (glEs?.IntValue is long glVal && glVal > 0)
                    {
                        var glInt = unchecked((int)glVal);
                        if (!result.RequiredGlEsVersion.HasValue || glInt > result.RequiredGlEsVersion.Value)
                            result.RequiredGlEsVersion = glInt;
                    }
                    if (isRequired && !string.IsNullOrEmpty(featName) && !result.RequiredFeatures.Contains(featName))
                        result.RequiredFeatures.Add(featName);
                }
                else if (elemName == "uses-library")
                {
                    var libName = attrs.FirstOrDefault(a => a.Name == "name")?.StringValue;
                    if (!string.IsNullOrEmpty(libName) && !result.UsesLibraries.Contains(libName))
                        result.UsesLibraries.Add(libName);
                }
                else if (elemName == "meta-data")
                {
                    var metaName = attrs.FirstOrDefault(a => a.Name == "name")?.StringValue;
                    if (!string.IsNullOrEmpty(metaName) && !result.MetaDataKeys.Contains(metaName))
                        result.MetaDataKeys.Add(metaName);
                    if (metaName == "com.android.vending.splits.required")
                    {
                        var metaVal = attrs.FirstOrDefault(a => a.Name == "value");
                        if (metaVal is not null && metaVal.IntValue.HasValue && metaVal.IntValue.Value != 0)
                            result.IsSplitRequired = true;
                    }
                }
                else if (elemName == "activity")
                {
                    inActivity = true;
                    inAlias = false;
                    currentActivity = attrs.FirstOrDefault(a => a.Name == "name")?.StringValue;
                    currentActivityLabel = attrs.FirstOrDefault(a => a.Name == "label")?.StringValue;
                    hasMainAction = false;
                    hasLauncherCategory = false;
                }
                else if (elemName == "activity-alias")
                {
                    inAlias = true;
                    inActivity = false;
                    currentActivity = attrs.FirstOrDefault(a => a.Name == "name")?.StringValue;
                    currentAliasTarget = attrs.FirstOrDefault(a => a.Name == "targetActivity")?.StringValue;
                    hasMainAction = false;
                    hasLauncherCategory = false;
                }
                else if (elemName == "intent-filter" && (inActivity || inAlias))
                {
                    inIntentFilter = true;
                    hasMainAction = false;
                    hasLauncherCategory = false;
                }
                else if (elemName == "action" && inIntentFilter)
                {
                    var name = attrs.FirstOrDefault(a => a.Name == "name")?.StringValue;
                    if (name == "android.intent.action.MAIN") hasMainAction = true;
                }
                else if (elemName == "category" && inIntentFilter)
                {
                    var name = attrs.FirstOrDefault(a => a.Name == "name")?.StringValue;
                    if (name == "android.intent.category.LAUNCHER") hasLauncherCategory = true;
                }
            }
            else if (chunkType == ChunkEndElem && chunkSize >= 24)
            {
                var elemName = GetPoolString(strings, ReadU32(chunkSpan, 20));
                if (elemName == "intent-filter" && inIntentFilter)
                {
                    if (hasMainAction && hasLauncherCategory && result.LaunchActivity is null)
                    {
                        var candidate = inAlias ? (currentActivity ?? currentAliasTarget) : currentActivity;
                        if (!string.IsNullOrEmpty(candidate))
                            result.LaunchActivity = NormalizeComponentName(result.PackageName, candidate);
                    }
                    inIntentFilter = false;
                    hasMainAction = false;
                    hasLauncherCategory = false;
                }
                else if (elemName == "activity")
                {
                    inActivity = false;
                    currentActivity = null;
                    currentActivityLabel = null;
                    _ = currentActivityLabel;
                }
                else if (elemName == "activity-alias")
                {
                    inAlias = false;
                    currentActivity = null;
                    currentAliasTarget = null;
                }
            }

            offset += (int)chunkSize;
        }

        return result;
    }

    public static ArscLookup ParseResourcesArsc(ReadOnlySpan<byte> data, HashSet<uint> wantedIds)
    {
        var lookup = new ArscLookup();
        if (wantedIds.Count == 0 || data.Length < 12) return lookup;
        if (ReadU16(data, 0) != ChunkTable) return lookup;

        var headerSize = ReadU16(data, 2);
        var fileSize = ReadU32(data, 4);
        if (headerSize < 12 || fileSize > (uint)data.Length) return lookup;

        string[] globalStrings = [];
        int offset = headerSize;
        var end = (int)fileSize;

        while (offset + 8 <= end)
        {
            var type = ReadU16(data, offset);
            var hSize = ReadU16(data, offset + 2);
            var cSize = ReadU32(data, offset + 4);
            if (hSize < 8 || cSize < hSize || offset + cSize > (long)end) break;

            var chunk = data.Slice(offset, (int)cSize);
            if (type == ChunkStringPool)
            {
                globalStrings = ParseStringPool(chunk);
            }
            else if (type == ChunkTablePkg && chunk.Length >= 288)
            {
                var pkgId = ReadU32(chunk, 8);
                int pkgOff = hSize;
                while (pkgOff + 8 <= chunk.Length)
                {
                    var st = ReadU16(chunk, pkgOff);
                    var sh = ReadU16(chunk, pkgOff + 2);
                    var sc = ReadU32(chunk, pkgOff + 4);
                    if (sh < 8 || sc < sh || pkgOff + sc > (long)chunk.Length) break;

                    if (st == ChunkTableType && sc >= 20)
                    {
                        var typeChunk = chunk.Slice(pkgOff, (int)sc);
                        var typeId = typeChunk[8];
                        var entryCount = ReadU32(typeChunk, 12);
                        var entriesStart = ReadU32(typeChunk, 16);
                        var offsetsBase = sh;

                        for (uint ei = 0; ei < entryCount; ++ei)
                        {
                            uint resId = (pkgId << 24) | ((uint)typeId << 16) | ei;
                            if (!wantedIds.Contains(resId)) continue;
                            var offPos = offsetsBase + (int)(ei * 4);
                            if (offPos + 4 > typeChunk.Length) break;
                            var entryOff = ReadU32(typeChunk, offPos);
                            if (entryOff == 0xFFFFFFFFu) continue;
                            var ePos = (int)(entriesStart + entryOff);
                            if (ePos + 8 > typeChunk.Length) continue;
                            var flags = ReadU16(typeChunk, ePos + 2);
                            if ((flags & 0x0001) != 0) continue; // complex bag entry
                            if (ePos + 16 > typeChunk.Length) continue;
                            var valType = typeChunk[ePos + 11];
                            var valData = ReadU32(typeChunk, ePos + 12);
                            if (valType == TypeString)
                            {
                                var s = GetPoolString(globalStrings, valData);
                                if (!string.IsNullOrEmpty(s)) lookup.Add(resId, s);
                            }
                        }
                    }

                    pkgOff += (int)sc;
                }
            }

            offset += (int)cSize;
        }

        return lookup;
    }

    public static string NormalizeComponentName(string packageName, string activityName)
    {
        if (activityName.StartsWith('.'))
            return packageName + activityName;
        if (!activityName.Contains('.'))
            return $"{packageName}.{activityName}";
        return activityName;
    }

    private sealed record AxmlAttr(string Name, byte ValueType, string? StringValue, string? RawValue, long? IntValue);

    private static List<AxmlAttr> ReadAttributes(
        ReadOnlySpan<byte> chunk,
        int attrOffset,
        int attrSize,
        int attrCount,
        string[] strings)
    {
        var list = new List<AxmlAttr>(attrCount);
        if (attrSize < 20) return list;
        for (int i = 0; i < attrCount; ++i)
        {
            int pos = attrOffset + i * attrSize;
            if (pos + 20 > chunk.Length) break;
            var nameIdx = ReadU32(chunk, pos + 4);
            var rawIdx = ReadU32(chunk, pos + 8);
            var dataType = chunk[pos + 15];
            var dataVal = ReadU32(chunk, pos + 16);

            var name = GetPoolString(strings, nameIdx);
            var rawStr = rawIdx == 0xFFFFFFFFu ? null : GetPoolString(strings, rawIdx);
            string? strVal = dataType == TypeString ? GetPoolString(strings, dataVal) : null;
            long? intVal = dataType switch
            {
                TypeReference => dataVal,
                TypeIntDec => unchecked((int)dataVal),
                TypeIntHex => dataVal,
                TypeIntBoolean => dataVal != 0 ? 1 : 0,
                TypeNull => null,
                _ => null
            };
            list.Add(new AxmlAttr(name, dataType, strVal, rawStr, intVal));
        }
        return list;
    }

    private static string[] ParseStringPool(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length < 28) return [];
        var stringCount = ReadU32(chunk, 8);
        var flags = ReadU32(chunk, 16);
        var stringsStart = ReadU32(chunk, 20);
        if (stringCount > 500_000 || stringsStart > (uint)chunk.Length) return [];

        bool isUtf8 = (flags & (1u << 8)) != 0;
        var result = new string[stringCount];

        for (uint i = 0; i < stringCount; ++i)
        {
            int offPos = 28 + (int)(i * 4);
            if (offPos + 4 > chunk.Length) break;
            var rel = ReadU32(chunk, offPos);
            long abs = stringsStart + (long)rel;
            if (abs < 0 || abs >= chunk.Length)
            {
                result[i] = string.Empty;
                continue;
            }
            var s = isUtf8
                ? ReadUtf8PoolString(chunk.Slice((int)abs))
                : ReadUtf16PoolString(chunk.Slice((int)abs));
            result[i] = s;
        }
        return result;
    }

    private static string ReadUtf8PoolString(ReadOnlySpan<byte> span)
    {
        int pos = 0;
        // Skip UTF-16 char count (1 or 2 bytes)
        if (!TryReadUtf8Length(span, ref pos, out _)) return string.Empty;
        // Read UTF-8 byte count
        if (!TryReadUtf8Length(span, ref pos, out var byteLen)) return string.Empty;
        if (pos + byteLen > span.Length) return string.Empty;
        return Encoding.UTF8.GetString(span.Slice(pos, byteLen));
    }

    private static bool TryReadUtf8Length(ReadOnlySpan<byte> span, ref int pos, out int length)
    {
        length = 0;
        if (pos >= span.Length) return false;
        int b = span[pos++];
        if ((b & 0x80) != 0)
        {
            if (pos >= span.Length) return false;
            length = ((b & 0x7F) << 8) | span[pos++];
        }
        else
        {
            length = b;
        }
        return true;
    }

    private static string ReadUtf16PoolString(ReadOnlySpan<byte> span)
    {
        if (span.Length < 2) return string.Empty;
        int pos = 0;
        int charLen = ReadU16(span, pos);
        pos += 2;
        if ((charLen & 0x8000) != 0)
        {
            if (span.Length < 4) return string.Empty;
            charLen = ((charLen & 0x7FFF) << 16) | ReadU16(span, pos);
            pos += 2;
        }
        int byteLen = charLen * 2;
        if (pos + byteLen > span.Length) return string.Empty;
        return Encoding.Unicode.GetString(span.Slice(pos, byteLen));
    }

    private static string GetPoolString(string[] pool, uint index) =>
        index < (uint)pool.Length ? pool[index] : string.Empty;

    private static ushort ReadU16(ReadOnlySpan<byte> s, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(offset, 2));

    private static uint ReadU32(ReadOnlySpan<byte> s, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(offset, 4));
}
