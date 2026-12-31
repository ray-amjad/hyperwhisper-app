param()

$ErrorActionPreference = "Stop"

function Assert-Match {
    param(
        [string] $Content,
        [string] $Pattern,
        [string] $Message
    )

    if (-not [regex]::IsMatch($Content, $Pattern, [System.Text.RegularExpressions.RegexOptions]::Singleline)) {
        throw $Message
    }
}

function Assert-NotMatch {
    param(
        [string] $Content,
        [string] $Pattern,
        [string] $Message
    )

    if ([regex]::IsMatch($Content, $Pattern, [System.Text.RegularExpressions.RegexOptions]::Singleline)) {
        throw $Message
    }
}

$ProjectRoot = Split-Path -Parent $PSScriptRoot
$RepoRoot = Resolve-Path (Join-Path $ProjectRoot "..\..\..")

$WindowsViewModel = Get-Content -Raw -LiteralPath (Join-Path $ProjectRoot "ViewModels\MainViewModel.cs")
$WindowsLimit = Get-Content -Raw -LiteralPath (Join-Path $ProjectRoot "Services\RecordingDurationLimit.cs")
$WindowsSettings = Get-Content -Raw -LiteralPath (Join-Path $ProjectRoot "Services\SettingsService.cs")
$WindowsStrings = Get-Content -Raw -LiteralPath (Join-Path $ProjectRoot "Resources\Strings.resx")
$RustMapping = Get-Content -Raw -LiteralPath (Join-Path $RepoRoot "shared-core-rs\crates\hw-backup\src\mapping\windows.rs")
$MacFlow = Get-Content -Raw -LiteralPath (Join-Path $RepoRoot "app\macos\hyperwhisper\Managers\AudioRecording\RecordingFlow\RecordingTranscriptionFlow.swift")
$MacStart = Get-Content -Raw -LiteralPath (Join-Path $RepoRoot "app\macos\hyperwhisper\Managers\AudioRecording\RecordingFlow\RecordingTranscriptionFlow+StartRecording.swift")
$MacStop = Get-Content -Raw -LiteralPath (Join-Path $RepoRoot "app\macos\hyperwhisper\Managers\AudioRecording\RecordingFlow\RecordingTranscriptionFlow+StopRecording.swift")

# macOS's cap is user-configurable (SettingsManager.maxRecordingDurationSeconds,
# default 1 hour, 0 = off) — the assertions below verify the setting-driven timer
# still auto-stops into transcription, not a hardcoded duration.
Assert-Match `
    -Content $MacFlow `
    -Pattern "var recordingMaxDurationTimer: Timer\?" `
    -Message "macOS must define a batch recording safety timer."

Assert-Match `
    -Content $MacStart `
    -Pattern "armRecordingMaxDurationTimer\(mode: mode, attemptId: attemptId\).*?maxRecordingDurationInterval.*?Timer\.scheduledTimer\(withTimeInterval: maxDuration.*?currentRecordingTriggerSource = \.autoStop.*?handleStopRecordingWithTranscription\(mode: mode, cancelled: false\)" `
    -Message "macOS batch recording must arm the user-configured cap and auto-stop into transcription, not cancellation."

Assert-Match `
    -Content $MacStop `
    -Pattern "recordingMaxDurationTimer\?\.invalidate\(\).*?recordingMaxDurationTimer = nil.*?recordingLifecycle\.stopRecording\(cancelled: cancelled\)" `
    -Message "macOS batch stop must clear the runaway timer before finalizing the recording."

Assert-Match `
    -Content $MacStop `
    -Pattern "guard !isStopInProgress else.*?Stop recording ignored because another stop is already in progress.*?return.*?stopState = \.inProgress\s+defer \{ stopState = \.idle \}" `
    -Message "macOS stop handler must acquire the stop latch at entry so queued manual and timer stops cannot double-finalize."

Assert-Match `
    -Content $WindowsViewModel `
    -Pattern "durationGuard = new RecordingDurationGuard\(_settingsService\.MaxRecordingDurationSeconds\);.*?_durationGuard = durationGuard;.*?_durationTimer\.Elapsed \+= \(s, e\) =>.*?var elapsed = DictationRecorder\.Duration;.*?if \(!durationGuard\.IsCurrent\(_durationGuard\)\)\s*\{\s*return;\s*\}\s*RecordingDuration = elapsed;\s*CheckRecordingDurationLimit\(durationGuard, elapsed\)" `
    -Message "Windows must read the cap once and ignore late timer ticks before using the elapsed time."

Assert-Match `
    -Content $WindowsViewModel `
    -Pattern "private void CheckRecordingDurationLimit\(RecordingDurationGuard guard, TimeSpan elapsed\).*?!guard\.TryTrip\(elapsed, _durationGuard\).*?recording_duration_limit_reached.*?DispatchToUi\(\(\) => _ = AutoStopRecordingAfterDurationLimitAsync\(guard\)\)" `
    -Message "Windows batch duration guard must be one-shot and dispatch normal auto-stop."

# The cap is a setting: 20 minutes (the default), 1 hour, 2 hours (the ceiling) or
# Off. A backup can restore any value up to the ceiling but never Off. These assertions are what stop a
# shared .hwbackup.json from weakening the guard: the guard clamps what it is built
# from, the setting clamps every read and write, and the shared core clamps the
# import path for all three heads.
Assert-Match `
    -Content $WindowsLimit `
    -Pattern "DefaultSeconds = 20 \* 60;.*?CeilingSeconds = 120 \* 60;.*?Off = 0;" `
    -Message "Windows must keep the 20-minute default, the 2-hour ceiling and Off as 0."

Assert-Match `
    -Content $WindowsLimit `
    -Pattern "public static int Clamp\(int seconds\) =>\s*seconds < 0 \? DefaultSeconds : Math\.Min\(seconds, CeilingSeconds\);" `
    -Message "An unusable cap must become the 20-minute default and a too-long one the 2-hour ceiling."

Assert-Match `
    -Content $WindowsLimit `
    -Pattern "public RecordingDurationGuard\(int configuredSeconds\).*?LimitSeconds = RecordingDurationLimit\.Clamp\(configuredSeconds\).*?Interlocked\.Exchange\(ref _tripped, 1\) == 0" `
    -Message "The guard must clamp the cap it runs under and trip only once."

Assert-Match `
    -Content $WindowsLimit `
    -Pattern "TryTrip\(TimeSpan elapsed, RecordingDurationGuard\? current\) =>\s*LimitSeconds != RecordingDurationLimit\.Off &&" `
    -Message "Only Off may keep the guard from stopping a recording."

Assert-Match `
    -Content $WindowsSettings `
    -Pattern "public int MaxRecordingDurationSeconds.*?RecordingDurationLimit\.Clamp\(_settings\.MaxRecordingDuration \?\? RecordingDurationLimit\.DefaultSeconds\).*?RecordingDurationLimit\.Clamp\(value\)" `
    -Message "SettingsService must clamp every MaxRecordingDurationSeconds read and write, and default to 20 minutes."

Assert-Match `
    -Content $RustMapping `
    -Pattern "WINDOWS_MAX_RECORDING_DURATION_CEILING_SECS: i64 = 120 \* 60;.*?Some\(secs\) if secs <= 0 => \{\s*flat\.remove\(" `
    -Message "The shared core must clamp an imported maxRecordingDuration to the same 2-hour ceiling and drop an imported Off."

Assert-Match `
    -Content $WindowsViewModel `
    -Pattern "if \(_isStoppingRecording\).*?stop already in progress.*?return;.*?_isStoppingRecording = true;.*?finally.*?_isStoppingRecording = false;" `
    -Message "Windows batch stop must be guarded against duplicate stop/transcribe flows."

# The two toast strings moved into Resources\Strings.resx behind Loc.S(), so the
# literal text is asserted where it now lives and the call site is asserted by key.
Assert-Match `
    -Content $WindowsViewModel `
    -Pattern 'private async Task AutoStopRecordingAfterDurationLimitAsync\(RecordingDurationGuard guard\).*?if \(!guard\.IsCurrent\(_durationGuard\) \|\| !IsRecording \|\| IsTranscribing\)\s*\{\s*return;\s*\}.*?ShowErrorToastRequested.*?errors\.recordingDurationLimit", RecordingDurationLimit\.WholeMinutes\(guard\.LimitSeconds\).*?await StopRecordingAndTranscribeAsync\(\)' `
    -Message "Windows batch auto-stop must preserve the recording by transcribing it."

Assert-Match `
    -Content $WindowsStrings `
    -Pattern "errors\.recordingDurationLimit.*?\{0\}-minute limit reached" `
    -Message "The batch auto-stop toast must name the limit the recording ran under."





Write-Host "Recording runaway guard verifier passed."
