using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HyperWhisper.SharedCore;
using Sentry;

namespace HyperWhisper.Services;

public static partial class SentryService
{
    // =========================================================================
    // REDACTION
    // =========================================================================

    /// <summary>
    /// The <c>beforeSend</c> body: drops denied extras and rewrites the signed-in
    /// user's Windows identifiers out of every field of an error event that can
    /// carry them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The fields, and why each one is here:
    /// <list type="bullet">
    /// <item><c>Extra</c> - the only field the filter covered before #932, and it
    /// matched on the KEY, which is why the exception message went out raw.</item>
    /// <item><c>Tags</c> - <c>selected_input_device_name</c> is a tag as well as an
    /// extra, and a Bluetooth endpoint is routinely named after its owner
    /// ("Bob's AirPods").</item>
    /// <item><c>SentryExceptions[].Value</c> - the Sentry issue TITLE, and the whole
    /// of HYPERWHISPER-Y5 / -YF / -Z1.</item>
    /// <item><c>Message</c> - <c>CaptureMessage</c> events. <c>Capture()</c> puts the
    /// caller's text in the <c>error_message</c> EXTRA instead, so Message is null
    /// on the events in this issue.</item>
    /// <item><c>ServerName</c> - remove the machine name that SendDefaultPii adds,
    /// even when it contains no account name.</item>
    /// <item><c>DebugImages[].CodeFile</c> / <c>.DebugFile</c> - the second door onto
    /// the very path HYPERWHISPER-Y5 / -YF / -Z1 are about. <c>AttachStacktrace</c>
    /// is on by design, so the SDK's own <c>DebugStackTrace</c> adds one debug image
    /// per managed module with <c>CodeFile = module.FullyQualifiedName</c>, and the
    /// installer is per-user
    /// (<c>setup-x64.iss</c>: <c>%LOCALAPPDATA%\Programs\HyperWhisper</c>). Those
    /// images are merged onto the event BEFORE <c>beforeSend</c> runs, so a clean
    /// title shipped in the same envelope as
    /// <c>"code_file":"C:\Users\bob\AppData\Local\Programs\..."</c>. They are
    /// REDACTED rather than dropped: the module file name is what makes a stack
    /// frame symbolicate, and #932 explicitly keeps the assembly simple name.</item>
    /// <item><c>Fingerprint</c> - <see cref="Capture"/>'s default fingerprint is
    /// <c>["{{ default }}", message, errorType]</c> and the caller's message can hold
    /// a path, so a redacted <c>value</c> rode beside a raw <c>fingerprint</c>. The
    /// literal <c>{{ default }}</c> directive is left alone - it is Sentry's grouping
    /// instruction, not data - and everything else goes through the redactor. That
    /// MERGES what used to be one Sentry group per account name into one group per
    /// fault, which is the grouping the fingerprint was always meant to express; it
    /// cannot split a group, because the redactor is a function of the text alone
    /// and two events that fingerprinted alike still do.</item>
    /// </list>
    /// </para>
    /// <para>
    /// The entries are mutated IN PLACE. <c>SentryExceptions</c> hands back the
    /// event's own <see cref="SentryException"/> objects, so writing the collection
    /// back would be a no-op on an event that has one - and NOT a no-op on an event
    /// that has none, where it replaces a null backing field with an empty one and
    /// adds an <c>"exception":{"values":[]}</c> key the event did not have. Same for
    /// <c>Message</c>, whose write-back was a self-assignment. The smoke suite pushes
    /// a real exception and a real message event through the SDK and asserts both.
    /// </para>
    /// <para>
    /// Every step is total: <see cref="Redact"/> never throws for any input, and
    /// nothing here indexes or parses. The outer <c>try</c> is a backstop for the
    /// step after this one, and it returns <c>null</c> - it DROPS the event - rather
    /// than returning what it was handed. That is not the conservative choice it
    /// looks like. In sentry-dotnet 4.12.1 the <c>beforeSend</c> invocation
    /// (<c>SentryClient.BeforeSendInternal</c>) already sits inside a <c>try</c>: a
    /// throw aborts the assignment that would have taken the sanitized result, the
    /// <c>catch</c> logs, and the method falls through to <c>return @event</c> - the
    /// ORIGINAL, un-sanitized event. So letting a throw escape publishes
    /// <c>C:\Users\bob\...</c>, and with <c>MaxBreadcrumbs = 0</c> even the SDK's own
    /// "BeforeSend callback failed" breadcrumb is dropped, so it would be silent.
    /// Losing one event is the cheaper failure. The identifiers are read ONCE per
    /// event rather than once per field.
    /// </para>
    /// </remarks>
    // internal (not private): test seam for HyperWhisper.SmokeTests via
    // InternalsVisibleTo (see HyperWhisper.csproj) - no other accessibility
    // change is intended.
    internal static SentryEvent? SanitizeEvent(SentryEvent sentryEvent)
        => SanitizeEventGuarded(sentryEvent, static () => BuildLiveRedactionRules());

    /// <summary>
    /// The <see cref="SanitizeEvent(SentryEvent)"/> seam: the same sanitization with
    /// the three identifiers supplied instead of read from the live environment.
    /// </summary>
    // internal (not private): test seam for HyperWhisper.SmokeTests via
    // InternalsVisibleTo (see HyperWhisper.csproj) - no other accessibility
    // change is intended.
    internal static SentryEvent? SanitizeEvent(
        SentryEvent sentryEvent,
        string? userProfileDirectory,
        string? localAppDataDirectory,
        string? userName)
        => SanitizeEventGuarded(
            sentryEvent,
            () => BuildRedactionRules(userProfileDirectory, localAppDataDirectory, userName));

    /// <summary>
    /// <see cref="SanitizeEvent(SentryEvent, WindowsIdentifiers)"/>, with a
    /// fault turned into a dropped event instead of an un-sanitized one.
    /// </summary>
    private static SentryEvent? SanitizeEventGuarded(
        SentryEvent sentryEvent,
        Func<WindowsIdentifiers> buildRules)
    {
        try
        {
            return SanitizeEvent(sentryEvent, buildRules());
        }
        catch (Exception ex)
        {
            // The exception's own text can hold the identifier this method exists to
            // remove, and this log line stays on the user's machine - but the type
            // name is all a maintainer needs to find the fault, so only that is
            // written. The log call itself is guarded: nothing in this catch may
            // escape, or the SDK ships the raw event.
            try
            {
                LoggingService.Debug(
                    $"SentryService: beforeSend sanitization failed ({ex.GetType().Name}); dropping the event");
            }
            catch
            {
                // Deliberately empty - see above.
            }

            return null;
        }
    }

    private static SentryEvent SanitizeEvent(SentryEvent sentryEvent, WindowsIdentifiers rules)
    {
        // Redact every extra whose key is not on the allow-list (a Bool or a number
        // survives under any key), and rewrite the user's Windows identifiers out of
        // every allowed String. The redacted branch is never re-examined, which is
        // what makes the "not already [redacted]" rule structural rather than a
        // second check.
        if (sentryEvent.Extra != null)
        {
            var sanitizedExtras = new Dictionary<string, object?>();
            foreach (var kvp in sentryEvent.Extra)
            {
                sanitizedExtras[kvp.Key] = SanitizeExtraValue(kvp.Key, kvp.Value, rules);
            }

            // Buffered first: SetExtra writes into the dictionary being enumerated.
            foreach (var kvp in sanitizedExtras)
            {
                sentryEvent.SetExtra(kvp.Key, kvp.Value);
            }
        }

        // The SDK can attach install and build paths after a caller has prepared
        // a safe report. A synthetic block has no original stack to symbolicate.
        var block = sentryEvent.Tags.TryGetValue("diagnostic_name", out var diagnostic)
            && diagnostic == "application_control_blocked";
        if (block || sentryEvent.SentryExceptions.Any(value =>
            value.Mechanism?.Type is "AppDomain.UnhandledException" or "UnobservedTaskException"))
        {
            sentryEvent.DebugImages = null;
            sentryEvent.SentryThreads = null;
        }

        var sanitizedTags = new Dictionary<string, string>();
        foreach (var kvp in sentryEvent.Tags)
        {
            sanitizedTags[kvp.Key] = Redact(kvp.Value, rules);
        }

        foreach (var kvp in sanitizedTags)
        {
            sentryEvent.SetTag(kvp.Key, kvp.Value);
        }

        foreach (var sentryException in sentryEvent.SentryExceptions)
        {
            if (block)
            {
                sentryException.Stacktrace = null;
            }
            if (sentryException.Value != null)
            {
                sentryException.Value = Redact(sentryException.Value, rules);
            }
        }

        var message = sentryEvent.Message;
        if (message != null)
        {
            // Each property is rewritten only when it is non-null, so a null
            // Formatted stays null rather than becoming "".
            if (message.Formatted != null)
            {
                message.Formatted = Redact(message.Formatted, rules);
            }

            if (message.Message != null)
            {
                message.Message = Redact(message.Message, rules);
            }
        }

        sentryEvent.ServerName = null;

        // Mutated in place, like the exception values above: the list and the images
        // in it belong to the event, and the SDK has already merged its own images
        // onto it. Null is left null - reading the property does not create the list,
        // and writing an empty one would add a "debug_meta" key the event never had.
        if (sentryEvent.DebugImages != null)
        {
            foreach (var debugImage in sentryEvent.DebugImages)
            {
                if (debugImage == null)
                {
                    continue;
                }

                if (debugImage.CodeFile != null)
                {
                    debugImage.CodeFile = Redact(debugImage.CodeFile, rules);
                }

                if (debugImage.DebugFile != null)
                {
                    debugImage.DebugFile = Redact(debugImage.DebugFile, rules);
                }
            }
        }

        // Count is read rather than a null check: Fingerprint is never null in 4.12.1.
        // The guard saves an allocation on the events that have no fingerprint, which
        // is most of them; it is NOT load-bearing for behaviour, because the
        // serializer omits an empty array either way. The DebugImages guard above IS
        // load-bearing - reading that property does not create the list, and writing
        // one would add a "debug_meta" key the SDK never wrote.
        if (sentryEvent.Fingerprint.Count > 0)
        {
            sentryEvent.Fingerprint = RedactFingerprint(sentryEvent.Fingerprint, rules);
        }

        return sentryEvent;
    }

    /// <summary>
    /// One fingerprint, redacted part by part, with Sentry's grouping directive left
    /// alone.
    /// </summary>
    /// <remarks>
    /// <c>{{ default }}</c> tells Sentry to fold its own grouping in beside these
    /// parts. It is an instruction, not data, and an account named <c>default</c>
    /// would otherwise turn it into <c>{{ %USER% }}</c> - a string Sentry does not
    /// recognise - and silently regroup every issue for that one user.
    /// </remarks>
    private static string[] RedactFingerprint(
        IReadOnlyList<string> fingerprint,
        WindowsIdentifiers rules)
    {
        var redacted = new string[fingerprint.Count];
        for (var i = 0; i < fingerprint.Count; i++)
        {
            var part = fingerprint[i];
            redacted[i] = part == null || part == SentryDefaultFingerprintDirective
                ? part!
                : Redact(part, rules);
        }

        return redacted;
    }

    /// <summary>
    /// Sentry's own grouping directive, which must survive redaction verbatim.
    /// </summary>
    private const string SentryDefaultFingerprintDirective = "{{ default }}";

    /// <summary>
    /// EVERY extra key whose String value may leave this machine. Matched EXACTLY,
    /// case and all (<see cref="StringComparer.Ordinal"/>). A key that is not here is
    /// redacted: its String, array, null or any other non-Bool, non-number value
    /// becomes <c>"[redacted]"</c>. See <see cref="SanitizeExtraValue"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This replaced a substring deny-list (<c>transcript</c> / <c>text</c> /
    /// <c>prompt</c> / <c>path</c>), the same move macOS made in #1887 (#805). That
    /// list over-matched - <c>transcript_id</c>,
    /// <c>transcription_provider_display_name</c> and
    /// <c>backend_empty_transcript_without_flag</c> arrived as <c>"[redacted]"</c> on
    /// every event of HYPERWHISPER-PA/-RM/-XR - and under-matched: a content key whose
    /// name holds none of the four words went out verbatim (#795). With an allow-list
    /// a key nobody reviewed stays hidden, so a new diagnostic fails safe.
    /// </para>
    /// <para>
    /// <b>To add a key</b>, decide from the VALUE it holds, never from its spelling.
    /// It may go here only if no value it can ever hold is user content: nothing
    /// spoken or typed, no prompt or transcript, no path, no user-chosen file name,
    /// no Mode name or vocabulary, no device name a person can rename, no device id,
    /// and no raw exception message or process output (those embed paths and server
    /// text). A key whose value is only ever a Bool or a number does not need to be
    /// here - but a key whose number falls back to a String such as
    /// <c>"unknown"</c> does, or the fallback arrives as <c>"[redacted]"</c>.
    /// </para>
    /// <para>
    /// Sent today but deliberately NOT on the list, so their String values arrive as
    /// <c>"[redacted]"</c>: <c>selected_input_device_name</c> (the no-speech
    /// diagnostic; <c>WaveInCapabilities.ProductName</c>, which a person can rename
    /// and a Bluetooth headset is named after its owner - it stays a TAG, where the
    /// identifier rewrite still applies) and <c>parakeet_stderr_tail</c> (the
    /// Parakeet daemon's own stderr, raw process output; only the account
    /// identifiers are scrubbed out of it). Ray's ruling 2026-10-07 (#1364): a device
    /// name or raw error text that can carry a person's name is personal data. The
    /// slug, exit code and line-count keys beside them still identify the failure.
    /// </para>
    /// <para>
    /// The <c>diagnostic_message</c> and <c>diagnostic_fingerprint</c> data of a
    /// diagnostic TRANSACTION are written by
    /// <see cref="PrepareDiagnosticTransactionData"/> itself, not from the caller's
    /// extras, so they are not looked up here. Tags are not looked up here either:
    /// they go through the identifier rewrite only, on both paths.
    /// </para>
    /// </remarks>
    // internal (not private): test seam for HyperWhisper.SmokeTests via
    // InternalsVisibleTo (see HyperWhisper.csproj) - no other accessibility
    // change is intended.
    internal static readonly IReadOnlySet<string> AllowedExtraKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        // Capture(). The caller's own description of the failure. Every caller
        // passes a fixed literal or a message built from fixed slugs - never an
        // exception's Message - and the identifier rewrite still runs on it.
        "error_message",

        // MainViewModel.ReportBackgroundModelLoadFailure. Trigger and engine are
        // fixed slugs, the model is the catalog model id, the exception is the
        // TYPE name only.
        "model_load_trigger", "model_load_engine", "model_load_model",
        "model_load_exception_type", "runtime_identifier", "is_arm64",

        // LocalLlmGpuLoadCrashStore.ReportRecoveredGpuLoadCrash. model_file is
        // Path.GetFileName of a catalog GGUF the app downloaded itself (there is no
        // import); gpu_name is the DXGI adapter description, a hardware model string.
        "model_file", "gpu_name", "gpu_vram", "crashed_backend", "fallback_backend",

        // LicenseNetworkService "License validation server error". endpoint is the
        // app's own validation URL, status the HTTP status, license_reason the
        // server's own reason slug.
        "endpoint", "status", "license_reason",

        // SmartPasteDiagnostics. paste_target_process is the target's process name,
        // which names an app, not anything typed into it (macOS sends the bundle id
        // the same way, paste_target_bundle_id).
        "paste_outcome", "paste_component", "paste_target_process", "paste_target_app_kind",
        "paste_had_captured_target", "paste_target_window_alive", "paste_target_window_minimized",
        "paste_focus_ready", "paste_focus_wait_ms", "paste_character_count",
        "paste_hide_from_clipboard_history", "paste_elapsed_ms", "paste_reported_once_per_run",

        // RenderThreadFailureRecovery.
        "hresult", "render_recovery", "capture_stage",

        // ApplicationControlDiagnostics block report. blocked_file_name is the
        // sanitized simple name of the app's own DLL or exe, already a tag.
        "blocked_file_name", "blocked_hresult",

        // ApplicationControlDiagnostics classifier load failure. Exception TYPE names
        // and HRESULTs only, never a message.
        "classifier_assembly_present", "classifier_file_size_bytes",
        "classifier_winverifytrust_hresult", "classifier_trust_probe_exception_type",
        "classifier_trust_probe_exception_hresult", "classifier_zone_id",
        "classifier_load_succeeded", "classifier_outer_exception_type", "classifier_outer_hresult",
        "classifier_innermost_exception_type", "classifier_innermost_hresult",

        // OptionalAssemblyGuard. Exception TYPE names and HRESULTs only.
        "optional_assembly_stage", "optional_assembly_outer_exception_type",
        "optional_assembly_outer_hresult", "optional_assembly_innermost_exception_type",
        "optional_assembly_innermost_hresult",

        // ParakeetTranscriptionService.BuildStartFailureFields (#854). The model id is
        // the catalog folder name, the language hint a language code.
        // Not parakeet_stderr_tail: raw process output, see above.
        "parakeet_failure", "parakeet_exit_code", "parakeet_engine", "parakeet_model_id",
        "parakeet_language_hint", "parakeet_ready_timeout_s", "parakeet_elapsed_ms",
        "parakeet_start_stage", "parakeet_stderr_line_count",

        // TranscriptionDiagnosticsService.BuildDiagnosticExtras (no-speech /
        // empty-recording transaction). diagnostic_record_id is a GUID the app
        // minted, not the transcript; audio_file_extension is the extension alone;
        // audio_analysis_error is "<exception type> (0x<HRESULT>)" or a fixed
        // sentence; mode_preset is the preset slug, never the user-typed Mode name;
        // provider_display_name and exception_provider are the provider's catalog
        // display name. Several of the numbers fall back to the String "unknown".
        // Not selected_input_device_name: a person can rename the microphone.
        "diagnostic_record_id", "audio_file_exists", "audio_file_extension",
        "audio_file_size_bytes", "audio_duration_seconds", "audio_sample_rate_hz",
        "audio_channels", "audio_peak_dbfs", "audio_rms_dbfs", "audio_non_silent_ratio",
        "audio_decoded_sample_count", "audio_measured_sample_count", "mode_preset",
        "provider_display_name", "capture_device_list_position", "provider_attempt_ms",
        "raw_result_length", "backend_request_id", "backend_stt_provider",
        "backend_http_status", "backend_response_latency_ms", "backend_empty_without_flag",
        "audio_analysis_error", "exception_type", "exception_code", "exception_provider",
        "exception_http_status",
    };

    /// <summary>
    /// Whether the Sentry privacy filter redacts this extra's content: true for
    /// every key that is not EXACTLY on <see cref="AllowedExtraKeys"/>.
    /// </summary>
    /// <remarks>
    /// A redacted key still keeps a Bool or a number value - see
    /// <see cref="SanitizeExtraValue"/>, which is the only place this is applied.
    /// </remarks>
    // internal (not private): test seam for HyperWhisper.SmokeTests via
    // InternalsVisibleTo (see HyperWhisper.csproj) - no other accessibility
    // change is intended.
    internal static bool IsRedactedExtraKey(string key) => !AllowedExtraKeys.Contains(key);

    /// <summary>
    /// The value one extra leaves the machine with. The single rule both the
    /// <c>beforeSend</c> path (<see cref="SanitizeEvent(SentryEvent)"/>) and the
    /// transaction path (<see cref="PrepareDiagnosticTransactionData"/>) apply, so
    /// the two cannot drift.
    /// </summary>
    /// <remarks>
    /// An allowed key keeps its value, with the user's Windows identifiers rewritten
    /// out of a String. A key that is not allowed keeps a Bool or a number - a
    /// measurement cannot hold speech or a name - and anything else (a String, an
    /// array, null, any object) becomes <c>"[redacted]"</c>. The same rule as macOS
    /// <c>SentryService.redactedValue(forKey:value:)</c>; issue #684 is the Bool that
    /// once shipped as <c>"[redacted]"</c>.
    /// </remarks>
    private static object? SanitizeExtraValue(string key, object? value, WindowsIdentifiers rules)
    {
        if (!IsRedactedExtraKey(key))
        {
            return value is string text ? Redact(text, rules) : value;
        }

        return value is bool
            or sbyte or byte or short or ushort or int or uint or long or ulong
            or float or double or decimal
            ? value
            : "[redacted]";
    }

    /// <summary>
    /// Replaces the signed-in user's Windows identifiers - profile directory,
    /// local-app-data directory and bare account name - with fixed tokens, and
    /// leaves the rest of the text alone.
    /// </summary>
    /// <remarks>
    /// <para>
    /// HYPERWHISPER-Y5/-YF/-Z1 put three real Windows account names in the Sentry
    /// issue TITLE. A <c>FileLoadException</c> message embeds the full install path,
    /// that path holds the account name, and the privacy filter in
    /// <c>SetBeforeSend</c> only ever rewrote <c>Extra</c> - matching on the KEY, so
    /// the exception's own message was never examined. The rule was already written
    /// down at <see cref="OptionalAssemblyGuard"/>: never the exception message and
    /// never <c>FileLoadException.FileName</c>, because both carry the installed
    /// path and that path holds the user's account name. This is what keeps it on
    /// the unhandled path, which does not go through that guard.
    /// </para>
    /// <para>
    /// The identifiers are read from the process rather than matched by pattern. The
    /// sentence around the path is localized by Windows - the German form of "an
    /// Application Control policy has blocked this file" is what HYPERWHISPER-Y5
    /// actually carries - but the PATH is not localized, so matching the literal
    /// directory is locale-proof. A <c>C:\Users\[^\\]+</c> regex is not: it misses a
    /// redirected profile and it misses a non-<c>C:</c> drive.
    /// </para>
    /// <para>
    /// This is ONE left-to-right scan over the input, not three passes of
    /// <c>string.Replace</c>. Three passes are wrong in two ways that a fourth pass
    /// cannot fix. Pass N+1 reads what pass N wrote, so an account named <c>User</c>
    /// - Microsoft's own default on a Windows dev VM image - turned the
    /// <c>%USERPROFILE%</c> token that had just removed it back into
    /// <c>%%USER%PROFILE%</c>, re-encoding the identifier the pass before had
    /// removed; <c>App</c> and <c>Data</c> did the same to <c>\AppData\</c>. And a
    /// substring match for the bare name has no idea where a word ends, so account
    /// <c>ed</c> shredded <c>HyperWhisper.Shar%USER%Core.dll</c> and account
    /// <c>c</c> shredded <c>0x800711%USER%7</c> - the two things this method exists
    /// to keep. The scan fixes both by construction: it only ever moves FORWARD over
    /// the input, so no rule can match a token this method itself emitted, and the
    /// bare name is matched only between boundaries (below).
    /// </para>
    /// <para>
    /// At a given position the LONGEST identifier wins, which is why
    /// the shared core sorts its rules. Local-app-data normally sits inside the
    /// profile, so a path under it reads <c>%LOCALAPPDATA%\...</c> rather than
    /// <c>%USERPROFILE%\AppData\Local\...</c> - the more specific answer, and the one
    /// that makes the two rules tell each other apart in a test. Neither rule is dead
    /// code: the profile rule is the only one that catches
    /// <c>C:\Users\bob\Documents\...</c>, and the local-app-data rule is the only one
    /// that catches a local-app-data directory redirected to another drive. That
    /// directory is read from the environment rather than from the special-folder
    /// API, because <c>AppPaths</c> owns that special folder (it applies the
    /// isolated-profile override).
    /// </para>
    /// <para>
    /// This deliberately does NOT do what <c>TelemetryPrivacy.SanitizeException</c>
    /// does on Linux. That throws away the message, the inner exception and the
    /// HRESULT. Here <c>0x800711C7</c> and the assembly simple name are the entire
    /// diagnosis, so only the identifiers go. The Linux blanket form is the fallback
    /// if maximum safety is ever wanted over diagnosis.
    /// </para>
    /// <para>
    /// Over-redaction is still possible and still accepted: an account named
    /// <c>System</c> turns a standalone occurrence of that word into <c>%USER%</c>.
    /// That is the safe direction for a privacy filter and it is how
    /// <see cref="IsRedactedExtraKey"/> already errs. The method is total - it never
    /// throws, for any input - because it runs inside <c>beforeSend</c>, and a throw
    /// there does NOT cost the event: sentry-dotnet 4.12.1 catches it and sends the
    /// event it was handed, un-sanitized. See
    /// <see cref="SanitizeEventGuarded"/>, which turns that into a dropped event.
    /// </para>
    /// </remarks>
    // internal (not private): test seam for HyperWhisper.SmokeTests via
    // InternalsVisibleTo (see HyperWhisper.csproj) - no other accessibility
    // change is intended.
    internal static string RedactUserIdentifiers(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return Redact(value, BuildLiveRedactionRules());
    }

    /// <summary>
    /// The <see cref="RedactUserIdentifiers(string?)"/> seam: the same redaction with
    /// the three identifiers supplied instead of read from the live environment.
    /// </summary>
    /// <remarks>
    /// The smoke tests need this. The live entry point reads the account of whoever
    /// is running it, so a case built on a fixed <c>C:\Users\testaccount\...</c>
    /// string would pass only on a machine owned by a user named <c>testaccount</c>
    /// and fail on the CI runner, where the profile is <c>C:\Users\runneradmin</c>.
    /// </remarks>
    // internal (not private): test seam for HyperWhisper.SmokeTests via
    // InternalsVisibleTo (see HyperWhisper.csproj) - no other accessibility
    // change is intended.
    internal static string RedactUserIdentifiers(
        string? value,
        string? userProfileDirectory,
        string? localAppDataDirectory,
        string? userName)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return Redact(
            value,
            BuildRedactionRules(userProfileDirectory, localAppDataDirectory, userName));
    }

    // Logging runs even before the native core loads and when Windows blocks it.
    // Cache the process identifiers and use the in-assembly rewrite on this hot path.
    private static readonly Lazy<WindowsIdentifiers> LogIdentifiers = new(BuildLiveRedactionRules);

    internal static string RedactLogIdentifiers(string value) => RedactManaged(value, LogIdentifiers.Value);

    /// <summary>
    /// The three identifiers of the signed-in user, read from the process.
    /// </summary>
    /// <remarks>
    /// Read ONCE per event rather than once per field: <c>SanitizeEvent</c> touches
    /// about eleven strings on a typical diagnostic event, and <c>Environment.UserName</c>
    /// P/Invokes <c>GetUserNameExW</c> with no BCL cache. Not cached ACROSS events -
    /// a static cache would need a memory barrier for a value that costs microseconds.
    /// </remarks>
    private static WindowsIdentifiers BuildLiveRedactionRules()
    {
        return BuildRedactionRules(
            ReadIdentifier(static () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            ReadIdentifier(static () => Environment.GetEnvironmentVariable("LOCALAPPDATA")),
            ReadIdentifier(static () => Environment.UserName));

        // An environment that refuses to be read must not cost the event, and must
        // not take the other two identifiers down with it either.
        static string? ReadIdentifier(Func<string?> read)
        {
            try
            {
                return read();
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The three identifiers and their tokens, for the shared core's identifier rewrite
    /// (<c>hw_diag::identifiers</c>, pinned by <c>shared-conformance/redaction-vectors.json</c>).
    /// </summary>
    /// <remarks>
    /// Every decision about them is the core's: a blank value, a bare root or a bare drive
    /// (<c>C:\</c>) is not a rule, trailing separators are trimmed, the longest identifier wins
    /// at a position, a directory must end a path segment (<c>\</c> or <c>/</c>) so
    /// <c>C:\Users\bob</c> leaves <c>C:\Users\bobby</c> alone, and the bare account name must
    /// be a whole word (neither neighbour a letter or digit, the <c>char.IsLetterOrDigit</c>
    /// rule #932 settled on). The scan only moves forward, so an account named <c>User</c>
    /// cannot rewrite the <c>%USERPROFILE%</c> that just replaced it.
    /// </remarks>
    private static WindowsIdentifiers BuildRedactionRules(
        string? userProfileDirectory,
        string? localAppDataDirectory,
        string? userName)
        => new(userProfileDirectory, localAppDataDirectory, userName);

    /// <summary>
    /// The signed-in user's three identifiers. Deliberately a type of this assembly:
    /// nothing on the <c>beforeSend</c> path may name a type from
    /// HyperWhisper.SharedCore outside <see cref="RedactWithSharedCore"/>, or a blocked
    /// SharedCore DLL (#933) would throw before the guard and sentry-dotnet would send
    /// the raw event.
    /// </summary>
    private sealed record WindowsIdentifiers(
        string? UserProfileDirectory,
        string? LocalAppDataDirectory,
        string? UserName);

    /// <summary>
    /// One string through the identifier rewrite. Total. The shared core's rules
    /// (<c>hw_diag::identifiers</c>) when HyperWhisper.SharedCore loads; when it does not
    /// (Application Control, #933), the same rules in managed code
    /// (<see cref="ManagedIdentifierFallback"/>, compiled into this assembly), so the
    /// block report still names the blocked file with the account removed.
    /// </summary>
    private static string Redact(string value, WindowsIdentifiers rules)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        try
        {
            return RedactWithSharedCore(value, rules);
        }
        catch
        {
            return RedactManaged(value, rules);
        }
    }

    /// <summary>
    /// The only method on this path that names a HyperWhisper.SharedCore type. Not
    /// inlined, so a SharedCore load failure is raised at the call inside
    /// <see cref="Redact"/>'s <c>try</c>, not when its caller is compiled.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string RedactWithSharedCore(string value, WindowsIdentifiers rules)
    {
        var directories = new List<PortableRedactionDirectory>(2);
        if (rules.UserProfileDirectory is not null)
        {
            directories.Add(new PortableRedactionDirectory(rules.UserProfileDirectory, UserProfileToken));
        }

        if (rules.LocalAppDataDirectory is not null)
        {
            directories.Add(new PortableRedactionDirectory(rules.LocalAppDataDirectory, LocalAppDataToken));
        }

        return SharedCoreBridge.RedactUserIdentifiers(
            value,
            new PortableUserIdentifiers(directories, rules.UserName, UserToken));
    }

    // internal (not private): test seam for HyperWhisper.SmokeTests, which replays the
    // identifier vectors through the managed fallback as well.
    internal static string RedactManaged(
        string? value,
        string? userProfileDirectory,
        string? localAppDataDirectory,
        string? userName)
        => RedactManaged(value, new WindowsIdentifiers(userProfileDirectory, localAppDataDirectory, userName));

    private static string RedactManaged(string? value, WindowsIdentifiers rules)
        => ManagedIdentifierFallback.Redact(
            value,
            new[]
            {
                new KeyValuePair<string?, string>(rules.UserProfileDirectory, UserProfileToken),
                new KeyValuePair<string?, string>(rules.LocalAppDataDirectory, LocalAppDataToken),
            },
            rules.UserName,
            UserToken);

    private const string UserProfileToken = "%USERPROFILE%";
    private const string LocalAppDataToken = "%LOCALAPPDATA%";
    private const string UserToken = "%USER%";
}
