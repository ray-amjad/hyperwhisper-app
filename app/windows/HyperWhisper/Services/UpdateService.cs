using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using HyperWhisper.Localization;
using Microsoft.Win32;
using NetSparkleUpdater;
using NetSparkleUpdater.AppCastHandlers;
using NetSparkleUpdater.Enums;
using NetSparkleUpdater.Events;
using NetSparkleUpdater.Interfaces;
using NetSparkleUpdater.SignatureVerifiers;

namespace HyperWhisper.Services;

/// <summary>
/// UPDATE SERVICE
///
/// Manages automatic software updates using NetSparkle framework.
/// Follows the same singleton pattern as SentryService.
///
/// UPDATE FLOW:
/// 1. On app startup, if CheckForUpdatesAutomatically is enabled
/// 2. Silently check appcast URL for newer version
/// 3. If update found, show WPF dialog to user
/// 4. User can download/install or skip
/// 5. App relaunches after update installation
///
/// APPCAST URL:
/// https://www.hyperwhisper.com/appcast-windows.xml
///
/// SIGNATURE VERIFICATION:
/// Uses Ed25519 signatures for security (same as macOS Sparkle)
/// Public key must be generated and embedded before release.
/// During development, SecurityMode.Unsafe is used to skip verification.
/// </summary>
public static class UpdateService
{
    // =========================================================================
    // CONSTANTS
    // =========================================================================

    /// <summary>
    /// Appcast URL for Windows builds.
    /// This XML file contains version info, download URLs, and Ed25519 signatures.
    /// </summary>
    private const string AppcastUrl = "https://www.hyperwhisper.com/appcast-windows.xml";

    /// <summary>
    /// Ed25519 public key for signature verification.
    /// Generated with: netsparkle-generate-appcast --generate-keys
    /// Private key stored securely in 1Password.
    /// </summary>
    private const string Ed25519PublicKey = "6O28FZqlSb7s8LvcCb9+B/F8GbmLsbICkPkb/UgO6ro=";

    private const string InnoUninstallKeyPath =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{8F4E9A2B-3C5D-4E6F-A1B2-C3D4E5F6A7B8}_is1";

    // =========================================================================
    // STATE
    // =========================================================================

    private static SparkleUpdater? _sparkle;
    private static bool _isInitialized = false;
    private static string? _installerPath;
    private static string? _installerSignature;
    private static int _manualCheckInProgress = 0;
    private static int _updateShutdownRequested = 0;
    private static int _installerLaunched = 0;
    private static string? _launchingInstallerPath;

    /// <summary>The download path that currently owns the launch slot, or null (smoke tests).</summary>
    internal static string? ActiveLaunchInstallerPath => Volatile.Read(ref _launchingInstallerPath);

    // Set by PrepareInstallerLaunch (pre-shutdown) and consumed by
    // StartInstallerProcess (exit-time). The lock stream is held OPEN across the
    // shutdown so the verified installer bytes stay immutable until launch
    // (FileShare.Read denies write/delete but permits the installer's own
    // read+execute). On abnormal process death the OS releases the handle.
    private static FileStream? _installerLockStream;
    private static ProcessStartInfo? _installerStartInfo;

    public static bool IsUpdateShutdownRequested => Volatile.Read(ref _updateShutdownRequested) == 1;

    // =========================================================================
    // INITIALIZATION
    // =========================================================================

    /// <summary>
    /// Initialize the update service.
    /// Call this early in app startup (after settings are loaded).
    /// Only starts update loop if user has enabled automatic updates.
    /// </summary>
    public static void Initialize()
    {
        if (_isInitialized)
        {
            LoggingService.Debug("UpdateService: Already initialized, skipping");
            return;
        }

        try
        {
            LoggingService.Info("UpdateService: Initializing NetSparkle updater");

            // Create signature verifier
            // IMPORTANT: Before release, set Ed25519PublicKey and use SecurityMode.Strict
            var signatureVerifier = CreateSignatureVerifier();

            // Determine architecture string for appcast filtering
            // Appcast items use sparkle:os="windows-x64" or "windows-arm64"
            var archString = GetArchitectureString();
            LoggingService.Info($"UpdateService: Running on architecture: {archString}");

            // Create SparkleUpdater with appropriate signature verification
            _sparkle = new SparkleUpdater(AppcastUrl, signatureVerifier)
            {
                // Use custom themed UI factory for update dialogs
                UIFactory = new HyperWhisperUIFactory(),

                // Don't automatically relaunch - let user control timing
                RelaunchAfterUpdate = false
            };

            // Filter appcast items by architecture so users only see updates for their arch
            _sparkle.AppCastHelper.AppCastFilter = new ArchitectureAppCastFilter(archString);

            // LIFECYCLE EVENT HANDLERS
            // Log all update events for debugging
            _sparkle.UpdateDetected += OnUpdateDetected;
            _sparkle.DownloadStarted += OnDownloadStarted;
            _sparkle.DownloadFinished += OnDownloadFinished;
            _sparkle.DownloadHadError += OnDownloadError;
            _sparkle.PreparingToExit += OnPreparingToExit;
            // Second guard on NetSparkle's own installer path (issue #2903).
            _sparkle.InstallerProcessAboutToStart += OnInstallerProcessAboutToStart;

            _isInitialized = true;
            LoggingService.Info("UpdateService: Initialization complete");

            // Start background update checking if enabled
            if (SettingsService.Instance.CheckForUpdatesAutomatically)
            {
                StartBackgroundCheck();
            }
            else
            {
                LoggingService.Info("UpdateService: Automatic updates disabled by user preference");
            }
        }
        catch (Exception ex)
        {
            LoggingService.Error("UpdateService: Failed to initialize", ex);
            // Don't throw - update service failing shouldn't crash the app
        }
    }

    /// <summary>
    /// Start the background update check loop.
    /// Checks once on startup (after short delay) then periodically.
    /// </summary>
    public static void StartBackgroundCheck()
    {
        if (_sparkle == null)
        {
            LoggingService.Warn("UpdateService: Cannot start check - not initialized");
            return;
        }

        try
        {
            LoggingService.Info("UpdateService: Starting background update check");

            // StartLoop parameters:
            // - doInitialCheck: true = check immediately on startup
            // - forceInitialCheck: false = respect "skip this version" preferences
            _sparkle.StartLoop(doInitialCheck: true, forceInitialCheck: false);
        }
        catch (Exception ex)
        {
            LoggingService.Error("UpdateService: Failed to start background check", ex);
        }
    }

    /// <summary>
    /// Stop the background update check loop.
    /// Call when user disables automatic updates.
    /// </summary>
    public static void StopBackgroundCheck()
    {
        if (_sparkle == null) return;

        try
        {
            LoggingService.Info("UpdateService: Stopping background update check");
            _sparkle.StopLoop();
        }
        catch (Exception ex)
        {
            LoggingService.Error("UpdateService: Failed to stop background check", ex);
        }
    }

    /// <summary>
    /// Manually check for updates at user request.
    /// Shows NetSparkle UI dialogs for results.
    /// </summary>
    public static async Task CheckForUpdatesNow()
    {
        if (Interlocked.Exchange(ref _manualCheckInProgress, 1) == 1)
        {
            LoggingService.Info("UpdateService: Manual update check already in progress");
            return;
        }

        // GUARD CLAUSE: Check if initialized
        try
        {
            if (_sparkle == null)
            {
                LoggingService.Warn("UpdateService: Cannot check - not initialized");
                throw new InvalidOperationException("Update service not initialized");
            }

            LoggingService.Info("UpdateService: Manual update check requested by user");

            // Use the quiet status API and show result UI ourselves. The
            // NetSparkle user-request UI task can remain incomplete after the
            // no-update dialog closes, leaving About/tray controls disabled.
            var updateInfo = await _sparkle.CheckForUpdatesQuietly(ignoreSkippedVersions: false);
            ShowManualCheckResult(updateInfo);
        }
        catch (Exception ex)
        {
            LoggingService.Error("UpdateService: Manual check failed", ex);
            throw;
        }
        finally
        {
            Interlocked.Exchange(ref _manualCheckInProgress, 0);
        }
    }

    /// <summary>
    /// Shutdown the update service.
    /// Call on app exit to clean up resources.
    /// </summary>
    public static void Shutdown()
    {
        if (!_isInitialized || _sparkle == null) return;

        try
        {
            LoggingService.Debug("UpdateService: Shutting down");
            _sparkle.StopLoop();
            _sparkle.Dispose();
            _sparkle = null;
            _isInitialized = false;
            LoggingService.Debug("UpdateService: Shutdown complete");
        }
        catch (Exception ex)
        {
            LoggingService.Error("UpdateService: Error during shutdown", ex);
        }
    }

    private static void ShowManualCheckResult(UpdateInfo updateInfo)
    {
        if (_sparkle == null)
            throw new InvalidOperationException("Update service not initialized");

        var uiFactory = _sparkle.UIFactory
            ?? throw new InvalidOperationException("Update UI factory not initialized");

        switch (updateInfo.Status)
        {
            case UpdateStatus.UpdateAvailable:
                _sparkle.ShowUpdateNeededUI(updateInfo.Updates, isUpdateAlreadyDownloaded: false);
                break;
            case UpdateStatus.UpdateNotAvailable:
                uiFactory.ShowVersionIsUpToDate();
                break;
            case UpdateStatus.UserSkipped:
                uiFactory.ShowVersionIsSkippedByUserRequest();
                break;
            case UpdateStatus.CouldNotDetermine:
            default:
                throw new InvalidOperationException(Loc.S("update.error.appcast"));
        }
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    /// <summary>
    /// Get the architecture string for appcast filtering.
    /// Returns "windows-x64" or "windows-arm64" based on current process architecture.
    /// </summary>
    private static string GetArchitectureString()
    {
        return RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "windows-x64",
            Architecture.Arm64 => "windows-arm64",
            Architecture.X86 => "windows-x86",
            _ => "windows" // Fallback
        };
    }

    /// <summary>
    /// Build the Ed25519 signature verifier used both for NetSparkle's download-time
    /// check and our launch-time re-verification, so the two can never diverge.
    /// Production embeds a public key (OnlyVerifySoftwareDownloads); development with
    /// no key configured falls back to Unsafe so updates can still be tested locally.
    ///
    /// NOTE: in OnlyVerifySoftwareDownloads NetSparkle answers
    /// <see cref="ValidationResult.Unchecked"/> (not Invalid) for a missing or blank
    /// signature, so the result alone does not refuse an unsigned installer. The
    /// launch gate is <see cref="IsInstallerLaunchAllowed"/> (issue #2903).
    /// Internal so the smoke tests can pin that NetSparkle behaviour against the
    /// real production verifier.
    /// </summary>
    internal static Ed25519Checker CreateSignatureVerifier()
    {
        SecurityMode securityMode;
        string publicKey;

        if (string.IsNullOrWhiteSpace(Ed25519PublicKey))
        {
            LoggingService.Warn("UpdateService: No Ed25519 public key configured - signature verification DISABLED (development mode)");
            securityMode = SecurityMode.Unsafe;
            publicKey = "placeholder"; // Ed25519Checker requires non-empty key even in Unsafe mode
        }
        else
        {
            securityMode = SecurityMode.OnlyVerifySoftwareDownloads;
            publicKey = Ed25519PublicKey;
        }

        return new Ed25519Checker(securityMode, publicKey);
    }

    /// <summary>
    /// True when this build embeds the production Ed25519 public key. With a key,
    /// every installer must carry a valid signature; without one (development) the
    /// verifier runs in Unsafe mode and unsigned installers are allowed.
    /// </summary>
    internal static bool HasPublicKey => !string.IsNullOrWhiteSpace(Ed25519PublicKey);

    /// <summary>
    /// The launch decision for a re-verification result (issue #2903).
    /// <see cref="ValidationResult.Valid"/> launches; <see cref="ValidationResult.Invalid"/>
    /// never does. <see cref="ValidationResult.Unchecked"/> launches ONLY when no public
    /// key is configured (development build): with the production key set, NetSparkle's
    /// OnlyVerifySoftwareDownloads mode reports a missing signature as Unchecked, and
    /// launching on that would let anyone who can edit the appcast ship an arbitrary
    /// .exe just by deleting <c>sparkle:edSignature</c>. Any other value is refused.
    /// </summary>
    internal static bool IsInstallerLaunchAllowed(ValidationResult result, bool hasPublicKey) => result switch
    {
        ValidationResult.Valid => true,
        ValidationResult.Invalid => false,
        ValidationResult.Unchecked => !hasPublicKey,
        _ => false,
    };

    /// <summary>
    /// Early gate in <see cref="OnDownloadFinished"/>: with a public key configured,
    /// an appcast item whose <c>sparkle:edSignature</c> is missing or blank cannot be
    /// verified and must not be launched (issue #2903). Without a key (development)
    /// the signature is not required.
    /// </summary>
    internal static bool IsDownloadSignaturePresentOrNotRequired(string? downloadSignature, bool hasPublicKey) =>
        !hasPublicKey || !string.IsNullOrWhiteSpace(downloadSignature);

    // =========================================================================
    // EVENT HANDLERS
    // =========================================================================

    /// <summary>
    /// Called when an update is detected in the appcast.
    /// </summary>
    private static void OnUpdateDetected(object? sender, UpdateDetectedEventArgs e)
    {
        var version = e.LatestVersion?.Version ?? "unknown";
        LoggingService.Info($"UpdateService: Update detected - v{version}");
    }

    /// <summary>
    /// Called when update download begins.
    /// </summary>
    internal static void OnDownloadStarted(AppCastItem? item, string path)
    {
        LoggingService.Info($"UpdateService: Download started - v{item?.Version ?? "unknown"} to {path}");
        // A new download starts with no verdict. Our own launch path does not read
        // the verdict, so a refusal never blocks a later signed update; it only
        // decides how a NetSparkle install request is reported (OnPreparingToExit).
        RecordInstallerVerdict(InstallerVerdict.None);
    }

    /// <summary>
    /// Called when update download completes successfully.
    /// Wrapped in try-catch because this fires from inside a NetSparkle callback
    /// (CreateAndShowProgressWindow → _actionToRunOnProgressWindowShown) and an
    /// unhandled exception tears down the WPF dispatcher context mid-callback,
    /// causing NullReferenceException (HYPERWHISPER-M0, 15 users).
    /// </summary>
    internal static void OnDownloadFinished(AppCastItem? item, string path)
    {
        try
        {
            LoggingService.Info($"UpdateService: Download completed - v{item?.Version ?? "unknown"}");

            // SECURITY (issue #2903): with the production key set, an appcast item
            // with no sparkle:edSignature reaches here as "Unchecked" from NetSparkle,
            // not "Invalid". Refuse it before anything is prepared or launched, and
            // BEFORE reserving the launch slot below, so an unsigned callback can never
            // make a concurrent signed download be dropped as a duplicate. It must not
            // touch the launch state either (that may belong to a concurrent signed
            // launch). Delete the unverified temp installer, unless it is the very file
            // a concurrent launch owns: it must never be run, and leaving it would only
            // let NetSparkle hand the same unsigned file back on the next check. If the
            // delete fails (antivirus holding it), OnPreparingToExit and
            // OnInstallerProcessAboutToStart still stop NetSparkle from running it.
            if (!IsDownloadSignaturePresentOrNotRequired(item?.DownloadSignature, HasPublicKey))
            {
                LoggingService.Error($"UpdateService: Appcast item v{item?.Version ?? "unknown"} has no Ed25519 signature - refusing to launch unsigned installer");
                SentryService.Capture(
                    new InvalidOperationException("Appcast item has no Ed25519 signature; installer launch refused"),
                    "Unsigned installer refused");
                RecordInstallerVerdict(InstallerVerdict.Refused);
                var ownedPath = Volatile.Read(ref _launchingInstallerPath);
                if (ownedPath == null || !IsSameInstallerPath(path, ownedPath))
                    TryDeleteInstaller(path);
                return;
            }

            // A manual check and the background loop can both finish a download and
            // arrive here. Only the first completed download owns the pending launch;
            // later callbacks must not overwrite its path/signature or delete the same
            // temp installer file while the installer is being verified and launched.
            var activeInstallerPath = Interlocked.CompareExchange(ref _launchingInstallerPath, path, null);
            if (activeInstallerPath != null)
            {
                LoggingService.Warn($"UpdateService: Installer launch already in progress, ignoring duplicate download: {path}");
                if (!IsSameInstallerPath(path, activeInstallerPath))
                    TryDeleteInstaller(path);
                return;
            }

            // Store installer path and the expected Ed25519 signature from the
            // (already-verified) appcast item. The signature is re-checked against
            // the on-disk file immediately before launch to close the TOCTOU window
            // where a same-user process could swap the installer in %TEMP%.
            _installerPath = path;
            _installerSignature = item?.DownloadSignature;

            // Launch installer and exit
            LaunchInstallerAndExit();
        }
        catch (Exception ex)
        {
            LoggingService.Error("UpdateService: OnDownloadFinished failed", ex);
            SentryService.Capture(ex, "OnDownloadFinished failed");
        }
    }

    /// <summary>
    /// Prepares the installer launch, shuts the application down gracefully, then
    /// starts the installer at exit.
    ///
    /// ORDER MATTERS twice over:
    /// - The installer runs with /FORCECLOSEAPPLICATIONS. If it starts before the
    ///   app exits, it can force-kill HyperWhisper.exe before App.OnExit flushes
    ///   Sentry and persistent state — so the actual Process.Start stays at exit.
    /// - Everything that can FAIL (path guards, lock acquisition, signature
    ///   re-verify, scope detection) runs HERE, pre-shutdown, via
    ///   PrepareInstallerLaunch. A failure leaves the app alive (and telemetry
    ///   working) instead of exiting into nothing.
    /// </summary>
    private static void LaunchInstallerAndExit()
    {
        if (!PrepareInstallerLaunch())
        {
            // Preparation failed and already logged/reset — do NOT register the
            // Exit handler or shut down; the app stays alive. Any refusal here
            // (missing file, lock failure, Invalid/Unchecked re-verify) is recorded
            // so a later NetSparkle "Install" click is reported as a refused file.
            RecordInstallerVerdict(InstallerVerdict.Refused);
            return;
        }

        RecordInstallerVerdict(InstallerVerdict.LaunchPrepared);

        var app = System.Windows.Application.Current;
        var dispatcher = app?.Dispatcher;

        // No WPF application means there is no orderly app exit to wait for.
        if (app == null || dispatcher == null)
        {
            StartInstallerProcess();
            return;
        }

        app.Exit += OnApplicationExitForUpdate;
        Interlocked.Exchange(ref _updateShutdownRequested, 1);
        SingleInstanceGuard.MarkUpdating();

        if (dispatcher.HasShutdownStarted)
        {
            LoggingService.Info("UpdateService: Shutdown already in progress; installer will launch after application exit");
            return;
        }

        // Exit app to allow installer to replace files
        LoggingService.Info("UpdateService: Shutting down for update installation");

        // Shutdown on UI thread — use BeginInvoke (async post) instead of Invoke
        // so the NetSparkle callback stack can unwind before we tear down WPF.
        // Invoke caused NullReferenceException (HYPERWHISPER-M0) because Shutdown()
        // destroyed the progress window while CreateAndShowProgressWindow was still
        // on the call stack.
        dispatcher.BeginInvoke(() =>
        {
            System.Windows.Application.Current?.Shutdown();
        });
    }

    /// <summary>
    /// Runs from base.OnExit's Exit event after App.OnExit has persisted state.
    /// Only Process.Start happens here (preparation ran pre-shutdown); Sentry is
    /// flushed by App.OnExit right after this returns, so exit-time captures from
    /// the launch still make it out.
    /// </summary>
    private static void OnApplicationExitForUpdate(object? sender, ExitEventArgs e)
    {
        if (sender is System.Windows.Application app)
        {
            app.Exit -= OnApplicationExitForUpdate;
        }

        StartInstallerProcess();
    }

    /// <summary>
    /// Runs every failable step of the installer launch BEFORE the app shuts
    /// down: path guards, installer lock acquisition, Ed25519 re-verification,
    /// install-scope detection, and ProcessStartInfo construction. Returns true
    /// when <see cref="StartInstallerProcess"/> only has Process.Start left to
    /// do. On any failure: logs + reports to Sentry (the app is still alive so
    /// telemetry works), releases the lock, resets launch state, returns false —
    /// and the caller must NOT shut the app down.
    /// </summary>
    private static bool PrepareInstallerLaunch()
    {
        if (string.IsNullOrEmpty(_installerPath))
        {
            LoggingService.Error("UpdateService: Cannot launch installer - path is null");
            ResetInstallerLaunchState();
            return false;
        }

        if (!File.Exists(_installerPath))
        {
            LoggingService.Error($"UpdateService: Cannot launch installer - file not found: {_installerPath}");
            ResetInstallerLaunchState();
            return false;
        }

        // SECURITY: Close the TOCTOU window completely by holding an exclusive
        // lock on the installer across verification AND launch. The installer sits
        // in user-writable %TEMP% from download until launch, so a same-user process
        // could swap it after a plain re-verify returns but before Process.Start.
        //
        // We open the file denying writes and DELETES (FileShare.Read only) so no
        // other process can replace, rename, truncate or delete it while our handle
        // is open. We then verify the signature against the on-disk bytes (which are
        // now immutable under our lock) and keep the handle open ACROSS THE APP
        // SHUTDOWN until the installer process has started — the launched Inno
        // Setup process only needs read+execute access, which FileShare.Read
        // permits. This guarantees the bytes the installer executes are the exact
        // bytes we verified.
        try
        {
            _installerLockStream = new FileStream(
                _installerPath,
                FileMode.Open,
                FileAccess.Read,
                // Deny write + delete from other processes; allow read so the
                // launched installer (and the signature verifier) can read it.
                FileShare.Read);
        }
        catch (Exception ex)
        {
            LoggingService.Error("UpdateService: Could not obtain exclusive lock on installer before launch - refusing to launch", ex);
            SentryService.Capture(ex, "Installer lock acquisition failed");
            ResetInstallerLaunchState();
            return false;
        }

        if (!ReVerifyInstallerSignature())
        {
            ResetInstallerLaunchState();
            return false;
        }

        try
        {
            // Detect whether the running app was installed per-machine (Program Files)
            // or per-user (%LOCALAPPDATA%\Programs). This drives both elevation and the
            // Inno scope flag so a silent update preserves the original install location.
            var isPerMachine = IsPerMachineInstall();

            LoggingService.Info(
                $"UpdateService: Prepared installer launch ({(isPerMachine ? "per-machine" : "per-user")}): {_installerPath}");

            // Launch installer with Inno Setup silent flags.
            //
            // Common flags:
            // /VERYSILENT             = No UI during install
            // /FORCECLOSEAPPLICATIONS = Force-close running HyperWhisper.exe (kills if needed)
            // Note: actual relaunch is handled by [Run] skipifnotsilent entry in .iss
            //
            // Scope flags (enabled because PrivilegesRequiredOverridesAllowed=dialog
            // implicitly allows command-line overrides):
            // /ALLUSERS    = Force all-users (per-machine) install. Without this,
            //                /VERYSILENT suppresses the scope dialog and Inno falls
            //                back to PrivilegesRequired=lowest, silently duplicating
            //                the app into %LOCALAPPDATA% instead of Program Files.
            // /CURRENTUSER = Force per-user install (keeps the existing scope explicit).
            //
            // A per-machine install must run elevated; Inno's manifest is asInvoker,
            // so ShellExecute does NOT auto-elevate. Verb="runas" requests UAC.
            _installerStartInfo = new ProcessStartInfo
            {
                FileName = _installerPath,
                UseShellExecute = true,
                Arguments = isPerMachine
                    ? "/VERYSILENT /FORCECLOSEAPPLICATIONS /ALLUSERS"
                    : "/VERYSILENT /FORCECLOSEAPPLICATIONS /CURRENTUSER",
                Verb = isPerMachine ? "runas" : string.Empty
            };
            return true;
        }
        catch (Exception ex)
        {
            LoggingService.Error("UpdateService: Failed to prepare installer launch", ex);
            SentryService.Capture(ex, "Installer launch preparation failed");
            ResetInstallerLaunchState();
            return false;
        }
    }

    /// <summary>
    /// Exit-time tail of the launch: Process.Start only — every failable step
    /// already ran in <see cref="PrepareInstallerLaunch"/> while the app was
    /// alive. If the start still fails (UAC decline, ShellExecute error), the
    /// app has already exited, so relaunch it instead of stranding the user.
    /// </summary>
    private static void StartInstallerProcess()
    {
        if (Interlocked.Exchange(ref _installerLaunched, 1) == 1)
        {
            return;
        }

        var startInfo = _installerStartInfo;
        if (startInfo == null)
        {
            LoggingService.Error("UpdateService: StartInstallerProcess called without a prepared launch");
            ResetInstallerLaunchState();
            return;
        }

        try
        {
            // The lock acquired in PrepareInstallerLaunch is still held here: the
            // file an attacker would need to swap cannot have been replaced
            // between the pre-shutdown verify and this launch.
            Process.Start(startInfo);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED (1223): user declined the UAC elevation prompt for a
            // per-machine update. Not a bug — don't report to Sentry. The app has
            // already shut down by now, so relaunch it; the update can be retried
            // from the new instance.
            LoggingService.Warn(
                "UpdateService: User cancelled UAC elevation; per-machine update not installed - relaunching app");
            RelaunchApplication();
        }
        catch (Exception ex)
        {
            LoggingService.Error("UpdateService: Failed to launch installer", ex);
            SentryService.Capture(ex, "Failed to launch installer");
            RelaunchApplication();
        }
        finally
        {
            // Release the lock only after the installer process has been started
            // (or on failure). The launched installer keeps its own read+execute
            // handle, so closing ours here does not interrupt it.
            _installerLockStream?.Dispose();
            _installerLockStream = null;
        }
    }

    /// <summary>
    /// Best-effort restart of HyperWhisper after an exit-time installer launch
    /// failure — the app committed to shutting down, so without this the user is
    /// left with nothing running and no update installed.
    /// </summary>
    private static void RelaunchApplication()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                LoggingService.Error("UpdateService: Cannot relaunch app - process path unresolved");
                return;
            }

            Process.Start(new ProcessStartInfo { FileName = exePath, UseShellExecute = true });
            LoggingService.Info("UpdateService: Relaunched app after installer launch failure");
        }
        catch (Exception ex)
        {
            LoggingService.Error("UpdateService: Failed to relaunch app after installer launch failure", ex);
            SentryService.Capture(ex, "App relaunch after installer failure failed");
        }
    }

    private static void ResetInstallerLaunchState()
    {
        _installerPath = null;
        _installerSignature = null;
        _installerStartInfo = null;
        _installerLockStream?.Dispose();
        _installerLockStream = null;
        Interlocked.Exchange(ref _installerLaunched, 0);
        Interlocked.Exchange(ref _launchingInstallerPath, null);
    }

    private static bool IsSameInstallerPath(string path, string activeInstallerPath)
    {
        try
        {
            path = Path.GetFullPath(path);
            activeInstallerPath = Path.GetFullPath(activeInstallerPath);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"UpdateService: Failed to normalize installer paths before duplicate cleanup: {ex.Message}");
        }

        return string.Equals(path, activeInstallerPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Best-effort deletion of a downloaded installer file. Used to clean up a duplicate
    /// download once another download has already started launching the installer, and
    /// to remove an unsigned installer that was refused before launch.
    /// </summary>
    private static void TryDeleteInstaller(string path)
    {
        if (string.IsNullOrEmpty(path))
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            LoggingService.Warn($"UpdateService: Failed to delete downloaded installer '{path}': {ex.Message}");
        }
    }

    /// <summary>
    /// Re-verifies the downloaded installer's Ed25519 signature against the on-disk
    /// file immediately before launch (TOCTOU protection — see callers). Callers must
    /// already hold an exclusive (write/delete-denying) handle on the file so the bytes
    /// verified here cannot be swapped before the installer is launched.
    /// Returns true if the file is safe to launch.
    ///
    /// The decision is <see cref="IsInstallerLaunchAllowed"/>: when a public key is
    /// embedded (production), a tampered file yields <see cref="ValidationResult.Invalid"/>
    /// and a missing/blank signature yields <see cref="ValidationResult.Unchecked"/>;
    /// both are rejected (issue #2903). Only when no key is configured (development)
    /// is Unchecked allowed, so local update testing is not broken.
    /// </summary>
    private static bool ReVerifyInstallerSignature()
    {
        var installerPath = _installerPath;
        if (string.IsNullOrEmpty(installerPath))
        {
            return false;
        }

        try
        {
            var verifier = CreateSignatureVerifier();
            var result = verifier.VerifySignatureOfFile(_installerSignature ?? string.Empty, installerPath);

            if (result == ValidationResult.Invalid)
            {
                LoggingService.Error("UpdateService: Installer signature failed re-verification before launch - refusing to launch (possible tampering)");
                SentryService.Capture(
                    new InvalidOperationException("Installer Ed25519 signature re-verification failed before launch"),
                    "Installer TOCTOU re-verification failed");
                return false;
            }

            var hasPublicKey = HasPublicKey;
            if (!IsInstallerLaunchAllowed(result, hasPublicKey))
            {
                // Production key set but nothing was verified (missing/blank
                // signature), or an unexpected result: refuse (issue #2903).
                LoggingService.Error($"UpdateService: Installer signature re-verification returned {result} with a public key configured - refusing to launch unverified installer");
                SentryService.Capture(
                    new InvalidOperationException($"Installer Ed25519 re-verification returned {result} with a public key configured"),
                    "Unverified installer refused");
                return false;
            }

            if (result == ValidationResult.Unchecked)
            {
                // Only reachable without a public key (development build).
                LoggingService.Warn("UpdateService: Installer signature not re-verified (no public key configured, development build) - launching unverified");
            }

            return true;
        }
        catch (Exception ex)
        {
            // Treat an unexpected verification failure as unsafe rather than launching blindly.
            LoggingService.Error("UpdateService: Installer signature re-verification threw - refusing to launch", ex);
            SentryService.Capture(ex, "Installer re-verification threw");
            return false;
        }
    }

    /// <summary>
    /// Determines whether the running app was installed per-machine (HKLM) versus
    /// per-user (HKCU). Registry scope is authoritative because users can choose a
    /// custom per-user destination outside %LOCALAPPDATA% during interactive setup.
    /// Falls back to the executable directory only when the installer registry entry
    /// is missing or ambiguous.
    /// </summary>
    private static bool IsPerMachineInstall()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                LoggingService.Warn(
                    "UpdateService: Could not resolve executable path; assuming per-machine install");
                return true;
            }

            if (TryGetPerMachineInstallFromRegistry(exePath, out var isPerMachine))
                return isPerMachine;

            // Fast path for missing registry entries: default per-user installs
            // live under %LOCALAPPDATA%.
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData)
                && exePath.StartsWith(localAppData, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Fallback: probe whether the install directory is writable without
            // elevation — that is the actual question the flag answers ("can the
            // installer replace files here as this user"). A custom per-user
            // destination outside %LOCALAPPDATA% probes writable → per-user; a
            // Program Files install probes UnauthorizedAccess/IO → per-machine.
            // Runs pre-shutdown (via PrepareInstallerLaunch), so a wrong answer is
            // visible in logs/Sentry rather than lost at exit.
            var installDirectory = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(installDirectory))
                return true;

            try
            {
                var probePath = Path.Combine(installDirectory, $".hw-write-probe-{Environment.ProcessId}");
                using (new FileStream(
                    probePath, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                {
                }
                LoggingService.Debug("UpdateService: Install scope probed as per-user (install dir writable unelevated)");
                return false;
            }
            catch (Exception probeEx) when (probeEx is UnauthorizedAccessException or IOException)
            {
                LoggingService.Debug($"UpdateService: Install scope probed as per-machine (install dir not writable: {probeEx.GetType().Name})");
                return true;
            }
        }
        catch (Exception ex)
        {
            LoggingService.Warn(
                $"UpdateService: Failed to detect install scope, assuming per-machine: {ex.Message}");
            return true;
        }
    }

    private static bool TryGetPerMachineInstallFromRegistry(string exePath, out bool isPerMachine)
    {
        isPerMachine = true;

        var currentUserMatches = TryGetInstallDirectory(
            RegistryHive.CurrentUser,
            out var currentUserInstallDirectory)
            && IsExecutableUnderDirectory(exePath, currentUserInstallDirectory);

        if (currentUserMatches)
        {
            LoggingService.Debug("UpdateService: Install scope detected from HKCU uninstall entry");
            isPerMachine = false;
            return true;
        }

        var localMachineMatches = TryGetInstallDirectory(
            RegistryHive.LocalMachine,
            out var localMachineInstallDirectory)
            && IsExecutableUnderDirectory(exePath, localMachineInstallDirectory);

        if (localMachineMatches)
        {
            LoggingService.Debug("UpdateService: Install scope detected from HKLM uninstall entry");
            isPerMachine = true;
            return true;
        }

        return false;
    }

    private static bool TryGetInstallDirectory(RegistryHive hive, out string installDirectory)
    {
        installDirectory = string.Empty;

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var uninstallKey = baseKey.OpenSubKey(InnoUninstallKeyPath);
            if (uninstallKey == null)
                return false;

            installDirectory =
                ReadRegistryString(uninstallKey, "InstallLocation")
                ?? ReadRegistryString(uninstallKey, "Inno Setup: App Path")
                ?? GetDirectoryFromDisplayIcon(ReadRegistryString(uninstallKey, "DisplayIcon"))
                ?? string.Empty;

            return !string.IsNullOrWhiteSpace(installDirectory);
        }
        catch (Exception ex)
        {
            LoggingService.Warn(
                $"UpdateService: Failed to read {hive} uninstall entry: {ex.Message}");
            return false;
        }
    }

    private static string? ReadRegistryString(RegistryKey key, string valueName)
    {
        var value = key.GetValue(valueName) as string;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? GetDirectoryFromDisplayIcon(string? displayIcon)
    {
        if (string.IsNullOrWhiteSpace(displayIcon))
            return null;

        var iconPath = displayIcon.Trim().Trim('"');
        var commaIndex = iconPath.LastIndexOf(',');
        if (commaIndex > 0)
            iconPath = iconPath[..commaIndex].Trim().Trim('"');

        return Path.GetDirectoryName(iconPath);
    }

    private static bool IsExecutableUnderDirectory(string exePath, string installDirectory)
    {
        try
        {
            var normalizedExePath = Path.GetFullPath(exePath);
            var normalizedInstallDirectory = Path
                .GetFullPath(installDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            return normalizedExePath.StartsWith(
                normalizedInstallDirectory,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            LoggingService.Warn(
                $"UpdateService: Failed to compare install paths: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Called when update download fails.
    /// </summary>
    private static void OnDownloadError(AppCastItem? item, string? path, Exception ex)
    {
        LoggingService.Error($"UpdateService: Download failed - v{item?.Version ?? "unknown"}", ex);
    }

    /// <summary>
    /// NetSparkle raises this before running ITS OWN installer path: the progress
    /// window's "Install" button (SparkleUpdater.ProgressWindowCompleted) and
    /// SparkleUpdater.InstallUpdate both call AskApplicationToSafelyCloseUp, and only
    /// run RunDownloadedInstaller (which writes a %TEMP%\&lt;guid&gt;.cmd that waits for
    /// this app to exit and then runs the download with no arguments) when this is
    /// not cancelled. That path bypasses everything our own launch does: the
    /// signature gate (#2903), the TOCTOU lock + re-verify, the install-scope flags
    /// and elevation. Our own path (OnDownloadFinished → LaunchInstallerAndExit) owns
    /// every install, so NetSparkle's is ALWAYS cancelled (see
    /// <see cref="IsSparkleInstallerRunAllowed"/>). The verdict only picks how loudly
    /// to report it.
    /// </summary>
    internal static void OnPreparingToExit(object? sender, CancelEventArgs e)
    {
        // Cancel FIRST: NetSparkle treats an exception thrown from this handler as
        // "OK to close" (AskApplicationToSafelyCloseUp catches and returns true).
        var verdict = CurrentInstallerVerdict;
        e.Cancel = !IsSparkleInstallerRunAllowed(verdict);
        try
        {
            ReportBlockedSparkleInstall("PreparingToExit", verdict);
        }
        catch
        {
            // Logging must never undo the cancel.
        }
    }

    /// <summary>
    /// Second guard on NetSparkle's own installer path, at the point it would start
    /// the .cmd (SparkleUpdater.RunDownloadedInstaller). Only reached if the
    /// PreparingToExit cancel was somehow skipped. Returning false makes NetSparkle
    /// skip Process.Start and raise InstallUpdateFailed(CanceledByUserViaEvent).
    /// </summary>
    internal static bool OnInstallerProcessAboutToStart(Process process, string downloadFilePath)
    {
        var verdict = CurrentInstallerVerdict;
        var allowed = IsSparkleInstallerRunAllowed(verdict);
        try
        {
            ReportBlockedSparkleInstall("InstallerProcessAboutToStart", verdict);
        }
        catch
        {
            // Logging must never undo the refusal.
        }
        return allowed;
    }

    private static void ReportBlockedSparkleInstall(string stage, InstallerVerdict verdict)
    {
        if (!ShouldReportSparkleInstallAttempt(verdict))
        {
            LoggingService.Info($"UpdateService: {stage} - our own installer launch is in progress; NetSparkle's installer run cancelled to avoid a second, unverified launch");
            return;
        }

        LoggingService.Error($"UpdateService: {stage} - NetSparkle tried to run an installer our launch path did not verify (verdict {verdict}) - cancelled");
        SentryService.Capture(
            new InvalidOperationException($"NetSparkle installer run blocked at {stage}; installer verdict {verdict}"),
            "NetSparkle installer run blocked");
    }

    // =========================================================================
    // INSTALLER VERDICT (issue #2903)
    // =========================================================================

    /// <summary>
    /// What our own launch path decided about the current download.
    /// </summary>
    internal enum InstallerVerdict
    {
        /// <summary>No download has reached our launch path yet (or a new one started).</summary>
        None = 0,
        /// <summary>Refused: unsigned, missing, lock failure, Invalid/Unchecked re-verify, or prep failure.</summary>
        Refused = 1,
        /// <summary>Verified and locked; our own launch runs it at app exit.</summary>
        LaunchPrepared = 2,
    }

    private static int _installerVerdict = (int)InstallerVerdict.None;

    internal static InstallerVerdict CurrentInstallerVerdict =>
        (InstallerVerdict)Volatile.Read(ref _installerVerdict);

    private static void RecordInstallerVerdict(InstallerVerdict verdict) =>
        Interlocked.Exchange(ref _installerVerdict, (int)verdict);

    /// <summary>
    /// Whether NetSparkle may run its own installer path. Never: a refused file must
    /// not run (#2903), a prepared launch would run twice (once unverified, with no
    /// scope flags or elevation), and a file our path never saw is unverified.
    /// </summary>
    internal static bool IsSparkleInstallerRunAllowed(InstallerVerdict verdict) => false;

    /// <summary>
    /// Whether a blocked NetSparkle install request is an error worth a Sentry event.
    /// Only the benign case (our own verified launch is already pending) is not.
    /// </summary>
    internal static bool ShouldReportSparkleInstallAttempt(InstallerVerdict verdict) =>
        verdict != InstallerVerdict.LaunchPrepared;

    // =========================================================================
    // APPCAST FILTER
    // =========================================================================

    /// <summary>
    /// Filters appcast items by CPU architecture so users only see updates
    /// matching their platform (e.g. windows-x64 vs windows-arm64).
    ///
    /// Also filters out versions &lt;= installed, because AppCastHelper skips
    /// its own version filtering when an IAppCastFilter is set.
    /// </summary>
    private sealed class ArchitectureAppCastFilter : IAppCastFilter
    {
        private readonly string _arch; // e.g. "windows-x64"

        public ArchitectureAppCastFilter(string arch)
        {
            _arch = arch;
        }

        public IEnumerable<AppCastItem> GetFilteredAppCastItems(SemVerLike installed, IEnumerable<AppCastItem> items)
        {
            return items
                .Where(item =>
                {
                    var os = item.OperatingSystem;

                    // Keep items with no OS set (universal)
                    if (string.IsNullOrEmpty(os))
                        return true;

                    // If OS contains a hyphen (e.g. "windows-x64"), require exact match
                    if (os.Contains('-'))
                        return string.Equals(os, _arch, StringComparison.OrdinalIgnoreCase);

                    // Generic "windows" (no hyphen) = universal fallback, keep it
                    return true;
                })
                .Where(item =>
                {
                    // Filter out versions <= installed
                    var itemVersion = SemVerLike.Parse(item.Version);
                    return itemVersion.CompareTo(installed) > 0;
                })
                .OrderByDescending(item => SemVerLike.Parse(item.Version), Comparer<SemVerLike>.Create(
                    (a, b) => a.CompareTo(b)))
                .ToList();
        }
    }
}
