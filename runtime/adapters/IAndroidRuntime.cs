using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WAR.Core.Models;

namespace WAR.Runtime.Adapters;

/// <summary>
/// Runtime-agnostic contract for integrating a real local Android-compatible
/// runtime with WAR Core. Runtime-specific logic must remain inside concrete
/// adapter implementations such as <see cref="TinydroidRuntimeAdapter"/>.
/// </summary>
public interface IAndroidRuntime
{
    string RuntimeId { get; }
    string DisplayName { get; }

    /// <summary>Detects whether the runtime executable and required system image are present.</summary>
    RuntimeDetectionResult DetectRuntime();

    /// <summary>Returns the detected runtime version string, or null if unknown/unavailable.</summary>
    string? GetRuntimeVersion();

    /// <summary>Checks host OS/hardware and optional APK compatibility against runtime capabilities.</summary>
    CompatibilityResult CheckCompatibility(HostSystemInfo host, ApkMetadata? apk = null);

    /// <summary>Starts the local runtime process if not already running; reuses an existing instance.</summary>
    Task<OperationResult> StartRuntime(CancellationToken cancellationToken = default);

    /// <summary>Requests graceful shutdown of the runtime process.</summary>
    Task<OperationResult> StopRuntime(CancellationToken cancellationToken = default);

    /// <summary>Returns true if the runtime process or its single-instance lock is currently active.</summary>
    bool IsRuntimeRunning();

    /// <summary>Establishes and verifies local loopback ADB connectivity to the runtime.</summary>
    Task<OperationResult> ConnectADB(CancellationToken cancellationToken = default);

    /// <summary>Installs a single APK file, reporting real transfer progress when available.</summary>
    Task<OperationResult> InstallAPK(
        string apkPath,
        bool replaceExisting,
        IProgress<int?>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Installs a split APK set atomically when supported by the runtime.</summary>
    Task<OperationResult> InstallSplitAPK(
        IReadOnlyList<string> apkPaths,
        bool replaceExisting,
        IProgress<int?>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Launches an installed Android application using its package name and optional activity.</summary>
    Task<OperationResult> LaunchApplication(
        string packageName,
        string? launchActivity = null,
        CancellationToken cancellationToken = default);

    /// <summary>Uninstalls a package from the runtime.</summary>
    Task<OperationResult> UninstallApplication(
        string packageName,
        CancellationToken cancellationToken = default);

    /// <summary>Returns installed packages reported by the runtime package manager.</summary>
    Task<OperationResult<IReadOnlyList<InstalledAppInfo>>> GetInstalledApplications(
        CancellationToken cancellationToken = default);

    /// <summary>Queries metadata for an installed package from the runtime.</summary>
    Task<OperationResult<InstalledAppInfo>> GetApplicationMetadata(
        string packageName,
        CancellationToken cancellationToken = default);

    /// <summary>Returns a live snapshot of runtime availability, PID, ADB state, and capabilities.</summary>
    RuntimeStatusSnapshot GetRuntimeStatus();
}
