# ASCII only (Windows PowerShell 5.1). Every check writes PASS/FAIL/INFO to results.txt.
$ErrorActionPreference='Continue'; $ProgressPreference='SilentlyContinue'
$BASE='C:\hw753'; $OUT="$BASE\out"; $SH="$OUT\shots"; New-Item -ItemType Directory -Force $SH | Out-Null
$arch=$env:ARCH; $repo=(Get-Location).Path; $here="$repo\.github\native-check"
$new="$repo\app\windows-installers\HyperWhisper-$($env:TESTVER)-$arch-Setup.exe"
$data="$env:LOCALAPPDATA\HyperWhisper"; $app="$env:LOCALAPPDATA\Programs\HyperWhisper"
$db="$data\hyperwhisper.db"; $set="$data\settings.json"
function Rec($s,$n,$d=''){ $l="{0:HH:mm:ss} {1,-4} {2} | {3}" -f (Get-Date),$s,$n,$d; Write-Host $l; Add-Content "$OUT\results.txt" $l }
function Check($n,$ok,$d=''){ if($ok){Rec 'PASS' $n $d}else{Rec 'FAIL' $n $d} }
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Windows.Forms,System.Drawing
Add-Type @"
using System; using System.Text; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class N {
 public delegate bool EP(IntPtr h, IntPtr l);
 [DllImport("user32.dll")] public static extern bool EnumWindows(EP p, IntPtr l);
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
 [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
 [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
 [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h,int x,int y,int w,int t,bool r);
 [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
 [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
 [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h,int n);
 [DllImport("user32.dll")] public static extern void mouse_event(uint f,uint x,uint y,uint d,int e);
 [DllImport("user32.dll")] public static extern void keybd_event(byte v,byte s,uint f,IntPtr e);
 public static string Title(IntPtr h){var s=new StringBuilder(512);GetWindowTextW(h,s,512);return s.ToString();}
 public static List<string> Wins(){var r=new List<string>();EnumWindows((h,l)=>{if(IsWindowVisible(h)){uint p;GetWindowThreadProcessId(h,out p);r.Add(h.ToInt64()+"\t"+p+"\t"+Title(h));}return true;},IntPtr.Zero);return r;}
}
"@
[void][N]::SetProcessDPIAware()
$script:shotN=0
function Shot($n){ try{ $script:shotN++; $b=[Windows.Forms.Screen]::PrimaryScreen.Bounds; $m=New-Object Drawing.Bitmap $b.Width,$b.Height; $g=[Drawing.Graphics]::FromImage($m); $g.CopyFromScreen(0,0,0,0,$m.Size); $m.Save(("{0}\{1:d2}-{2}.png" -f $SH,$script:shotN,$n)); $g.Dispose();$m.Dispose() }catch{ Rec 'INFO' "shot $n" $_ } }
function Wins($proc){ $ids=@(Get-Process $proc -EA SilentlyContinue | % Id); [N]::Wins() | % { $p=$_ -split "`t",3; if($ids -contains [int]$p[1]){ [pscustomobject]@{H=[IntPtr][int64]$p[0];T=$p[2]} } } }
function WaitWin($proc,$rx,$sec=40){ for($i=0;$i -lt $sec*2;$i++){ $w=Wins $proc | ? { $_.T -match $rx } | Select -First 1; if($w){return $w}; Start-Sleep -Milliseconds 500 } }
$TRUEC=[Windows.Automation.Condition]::TrueCondition
function Els($h){ try{ [Windows.Automation.AutomationElement]::FromHandle($h).FindAll('Descendants',$TRUEC) }catch{ @() } }
function Dump($h,$n){ $o=foreach($e in (Els $h)){ try{$c=$e.Current; "{0}`t{1}`t{2}`ten={3} off={4}`t{5}" -f $c.ControlType.ProgrammaticName,$c.Name,$c.AutomationId,$c.IsEnabled,$c.IsOffscreen,$c.BoundingRectangle}catch{} }; $o | Set-Content -Encoding UTF8 "$OUT\tree-$n.txt" }
function Find($h,$rx,$type=''){ foreach($e in (Els $h)){ try{ $c=$e.Current; if(($c.Name -match $rx -or ($c.AutomationId -and $c.AutomationId -match $rx)) -and -not $c.IsOffscreen -and (!$type -or $c.ControlType.ProgrammaticName -match $type)){ return $e } }catch{} } }
function ClickXY($x,$y){ [void][N]::SetCursorPos([int]$x,[int]$y); Start-Sleep -Milliseconds 200; [N]::mouse_event(2,0,0,0,0); Start-Sleep -Milliseconds 80; [N]::mouse_event(4,0,0,0,0); Start-Sleep -Milliseconds 400 }
function ClickEl($e){ $r=$e.Current.BoundingRectangle; ClickXY ($r.X+$r.Width/2) ($r.Y+$r.Height/2) }
function Click($h,$rx,$sec=15,$type=''){ for($i=0;$i -lt $sec*2;$i++){ $e=Find $h $rx $type; if($e -and $e.Current.IsEnabled){ ClickEl $e; return $true }; Start-Sleep -Milliseconds 500 }; Rec 'INFO' "no clickable '$rx'"; return $false }
function Has($h,$rx,$sec=10){ for($i=0;$i -lt $sec*2;$i++){ if(Find $h $rx){return $true}; Start-Sleep -Milliseconds 500 }; $false }
function Key([byte[]]$k){ foreach($v in $k){[N]::keybd_event($v,0,0,[IntPtr]::Zero);Start-Sleep -Milliseconds 60}; Start-Sleep -Milliseconds 120; [array]::Reverse($k); foreach($v in $k){[N]::keybd_event($v,0,2,[IntPtr]::Zero);Start-Sleep -Milliseconds 40} }
function Toggle{ Key @(0x11,0x12) }
function LogTxt{ $f=Get-ChildItem "$data\Logs\*.log" -EA SilentlyContinue | Sort LastWriteTime | Select -Last 1; if($f){ $s=[IO.File]::Open($f.FullName,'Open','Read','ReadWrite'); $r=New-Object IO.StreamReader $s; $t=$r.ReadToEnd(); $r.Dispose(); $t } else {''} }
function Sql($q){ $r=& python "$here\db.py" $db $q 2>&1 | Out-String; try{ @($r | ConvertFrom-Json | % {$_}) }catch{ Rec 'INFO' 'sql' $r; @() } }
function Rows{ (Sql 'select count(*) n from Transcripts')[0].n }
function Quit{ Get-Process HyperWhisper,HyperWhisper.WhisperWorker,parakeet-engine -EA SilentlyContinue | Stop-Process -Force; Start-Sleep 3 }
function StartApp{ Start-Process "$app\HyperWhisper.exe"; WaitWin HyperWhisper 'HyperWhisper' 60 }
function Pad{ Get-Process notepad -EA SilentlyContinue | Stop-Process -Force; Start-Sleep 1; $f="$BASE\pad-$(Get-Date -f HHmmssfff).txt"; Set-Content $f '' -NoNewline; Start-Process notepad $f; $w=WaitWin notepad ([IO.Path]::GetFileNameWithoutExtension($f)) 25; if($w){ [void][N]::MoveWindow($w.H,20,420,900,320,$true); Start-Sleep 1; ClickXY 420 600 }; $w }
function PadText($w){ $b=''; foreach($e in (Els $w.H)){ try{ if($e.Current.ControlType.ProgrammaticName -match 'Edit|Document'){ $p=$null; if($e.TryGetCurrentPattern([Windows.Automation.TextPattern]::Pattern,[ref]$p)){ $t=$p.DocumentRange.GetText(-1); if($t.Length -gt $b.Length){$b=$t} } elseif($e.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern,[ref]$p)){ $t=$p.Current.Value; if($t.Length -gt $b.Length){$b=$t} } } }catch{} }; $b }
function Play{ (New-Object Media.SoundPlayer "$BASE\speech.wav").PlaySync() }
function WaitIdle($before,$sec=90){ for($i=0;$i -lt $sec;$i++){ if((Rows) -gt $before){ $l=(Sql 'select * from Transcripts order by Date desc limit 1')[0]; if(($l.Text -and $l.Text -notmatch '^Processing') -or $l.FailedReason -or $i -gt 80){ return $l } }; Start-Sleep 1 } }
function Dictate($n){ $w=Pad; if(!$w){ Rec 'FAIL' "$n paste target" 'Notepad did not open'; return }
  $b=Rows; Toggle; Start-Sleep 2; Shot "$n-recording"; Play; Start-Sleep 1; Toggle; $l=WaitIdle $b; for($q=0;$q -lt 10 -and -not (PadText $w);$q++){ Start-Sleep 1 }; Start-Sleep 1
  $t=PadText $w; Shot "$n-pasted"; $d="history='$($l.Text)' model='$($l.TranscriptionProvider)/$($l.TranscriptionModelName)' secs=$($l.Duration) fail='$($l.FailedReason)'"
  Check "$n record to history" ($l.Text -match 'quick brown fox') $d; Check "$n paste into Notepad" ($t -match 'quick brown fox') "notepad='$t'" }
function SaveLogs($n){ New-Item -ItemType Directory -Force "$OUT\logs-$n" | Out-Null; Copy-Item "$data\Logs\*" "$OUT\logs-$n" -EA SilentlyContinue; Copy-Item $set "$OUT\logs-$n" -EA SilentlyContinue }
function Onboard($tag){ $w=WaitWin HyperWhisper 'Set up HyperWhisper' 60; if(!$w){ Rec 'FAIL' "$tag onboarding opens" ((Wins HyperWhisper | % T) -join '; '); Shot "$tag-none"; return $false }
  Rec 'PASS' "$tag onboarding opens"; Start-Sleep 3; if((Get-Process -Id $(($q=0);[void][N]::GetWindowThreadProcessId([N]::GetForegroundWindow(),[ref]$q);$q)).ProcessName -match 'StartMenu|Search'){ Key @(0x1B); Start-Sleep 1 }; $done=$false
  for($s=1;$s -le 14 -and -not $done;$s++){
    Start-Sleep 2; $h=$w.H; Dump $h "$tag-$s"; Shot "$tag-onb-$s"
    if(Find $h '^How do you want to transcribe'){ [void](Click $h 'On this PC' 5 'Button'); Start-Sleep 1; Shot "$tag-onb-$s-picked" }
    elseif(Find $h '^Choose a model'){ $m=Find $h '\bBase\b.*' 'Button'; if(!$m){$m=Find $h 'Base'}; if($m){ClickEl $m}; Start-Sleep 1; Shot "$tag-onb-$s-picked" }
    elseif(Find $h '^Download your model'){ if(-not (Find $h '^Model ready')){ [void](Click $h '^Download (?!your)' 5); Check "$tag model download" (Has $h '^Model ready' 240); Shot "$tag-onb-$s-ready" } }
    elseif(Find $h '^(Say something|Check your microphone\.)'){ $n=(@(Els $h | % { $_.Current.Name } | ? { $_ -match 'CABLE|System Default' }) | Select -Unique) -join '; '; Check "$tag microphone listed" ($n -match 'CABLE') $n }
    elseif(Find $h '^Two quick checks'){ Check "$tag shortcut registered" (Has $h '^Shortcut registered' 10) }
    elseif(Find $h '^Make one recording'){ if(Click $h '^Record$' 8 'Button'){ Start-Sleep 2; Play; Start-Sleep 1; [void](Click $h '^Stop Recording' 8 'Button'); $ok=Has $h 'quick brown fox' 90; Check "$tag try-it recording" $ok }; Shot "$tag-onb-$s-try"; Dump $h "$tag-$s-try" }
    if(Find $h '^You are ready to dictate'){ $done=$true }
    if(-not (Click $h '^PrimaryButton$' 20)){ break }
  }
  Start-Sleep 4; Check "$tag onboarding finishes" ($done -and -not (Wins HyperWhisper | ? T -match 'Set up HyperWhisper')); Shot "$tag-after"; return $done }
function PE($f){ $b=[IO.File]::ReadAllBytes($f); $o=[BitConverter]::ToInt32($b,60); '0x{0:x}' -f [BitConverter]::ToUInt16($b,$o+4) }
function Unins{ Get-ChildItem HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall,HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall -EA SilentlyContinue | % { Get-ItemProperty $_.PSPath } | ? DisplayName -match '^HyperWhisper' }
function Install($exe,$n){ $t=Get-Date; $p=Start-Process $exe -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/CURRENTUSER',"/LOG=$OUT\setup-$n.log" -PassThru; if(!$p.WaitForExit(300000)){ Shot "$n-setup-hang"; Rec 'FAIL' "$n setup" 'timed out'; return }
  $v=(Get-Item "$app\HyperWhisper.exe" -EA SilentlyContinue).VersionInfo.FileVersion; $u=Unins
  Check "$n setup" ($p.ExitCode -eq 0 -and $v) "exit=$($p.ExitCode) file=$v listed=$($u.DisplayVersion) entries=$(@($u).Count) secs=$([int]((Get-Date)-$t).TotalSeconds)" }

# ---- environment
$os=Get-CimInstance Win32_OperatingSystem; Rec 'INFO' 'machine' "$($os.Caption) $($os.BuildNumber) $env:PROCESSOR_ARCHITECTURE want=$arch screen=$([Windows.Forms.Screen]::PrimaryScreen.Bounds)"
try{ Set-DisplayResolution -Width 1600 -Height 1000 -Force -EA Stop }catch{ Rec 'INFO' 'resolution' "$_" }
$k='HKCU:\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone'
Rec 'INFO' 'mic consent' "global=$((Get-ItemProperty $k -EA SilentlyContinue).Value) desktop=$((Get-ItemProperty "$k\NonPackaged" -EA SilentlyContinue).Value)"
$k2=$k -replace '^HKCU','HKLM'
Rec 'INFO' 'mic consent, whole machine' "global=$((Get-ItemProperty $k2 -EA SilentlyContinue).Value) desktop=$((Get-ItemProperty "$k2\NonPackaged" -EA SilentlyContinue).Value)"
$script:hklm0=(Get-ItemProperty $k2 -EA SilentlyContinue).Value
function Consent($v){ foreach($x in $k,"$k\NonPackaged",$k2){ New-Item $x -Force -EA SilentlyContinue | Out-Null; Set-ItemProperty $x Value $v } }
Consent 'Allow'
# the runner's own first-run screens, not the app's
function Tidy{ Get-Process wsl,wslhost,WindowsTerminal -EA SilentlyContinue | Stop-Process -Force -EA SilentlyContinue
  1..6 | % { $z=Get-Process WWAHost,UserOOBEBroker -EA SilentlyContinue; if($z){ $sc=[Windows.Forms.Screen]::PrimaryScreen.Bounds; ClickXY ($sc.Width*0.84) ($sc.Height*0.86); Start-Sleep 2 } }
  if(Get-Process StartMenuExperienceHost -EA SilentlyContinue){ Shot 'tidy' } }
if($arch -eq 'arm64'){ Tidy; $script:jb=Start-Job { while($true){ Get-Process wsl,WindowsTerminal -EA SilentlyContinue | Stop-Process -Force -EA SilentlyContinue; Start-Sleep -Milliseconds 700 } } }
Invoke-WebRequest "https://builds.hyperwhisper.com/HyperWhisper-1.16.0-$arch-Setup.exe" -OutFile "$BASE\old.exe" -UseBasicParsing
Rec 'INFO' 'public 1.16.0' "bytes=$((Get-Item "$BASE\old.exe").Length) sha256=$((Get-FileHash "$BASE\old.exe").Hash)"
Rec 'INFO' 'test build' "bytes=$((Get-Item $new).Length) sha256=$((Get-FileHash $new).Hash) signature=$((Get-AuthenticodeSignature $new).Status)"
# keep the test installs away from live services
$env:SENTRY_DSN='http://none@127.0.0.1:9/1'
$hl=('hyperwhisper.com','www.hyperwhisper.com','builds.hyperwhisper.com','transcribe-prod-v2.hyperwhisper.com','transcribe-staging-v2.hyperwhisper.com','transcribe-dev-v2.hyperwhisper.com' | % { "0.0.0.0 $_" }) -join "`r`n"
for($i=0;$i -lt 20;$i++){ try{ [IO.File]::AppendAllText("$env:windir\System32\drivers\etc\hosts","`r`n$hl`r`n"); break }catch{ Start-Sleep 1 } }; ipconfig /flushdns | Out-Null; Check 'live services blocked' (((Get-Content "$env:windir\System32\drivers\etc\hosts") -match 'hyperwhisper').Count -eq 6)
# virtual audio cable
try{ Set-Service Audiosrv -StartupType Automatic; Start-Service AudioEndpointBuilder,Audiosrv }catch{ Rec 'INFO' 'audio service' "$_" }
Invoke-WebRequest https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip -OutFile "$BASE\vb.zip" -UseBasicParsing; Expand-Archive "$BASE\vb.zip" "$BASE\vb" -Force
Get-ChildItem "$BASE\vb" | % Name | Set-Content "$OUT\vb-files.txt"
foreach($c in Get-ChildItem "$BASE\vb\*.cat"){ $s=(Get-AuthenticodeSignature $c.FullName).SignerCertificate; if($s){ $st=New-Object Security.Cryptography.X509Certificates.X509Store 'TrustedPublisher','LocalMachine'; $st.Open('ReadWrite'); $st.Add($s); $st.Close() } }
$se=if($arch -eq 'arm64'){ Get-ChildItem "$BASE\vb\*Setup*arm*.exe" | Select -First 1 }; if(!$se){ $se=Get-Item "$BASE\vb\VBCABLE_Setup_x64.exe" }
$p=Start-Process $se.FullName -ArgumentList '-i','-h' -PassThru -WorkingDirectory "$BASE\vb"; [void]$p.WaitForExit(90000); Shot 'cable'; Start-Sleep 5; Restart-Service Audiosrv -Force -EA SilentlyContinue; Start-Sleep 5
$ep=(Get-PnpDevice -Class AudioEndpoint -EA SilentlyContinue | % { "$($_.FriendlyName)[$($_.Status)]" }) -join '; '; Check 'virtual microphone available' ($ep -match 'CABLE Output') "$($se.Name): $ep"
# made-up speech
Add-Type -AssemblyName System.Speech; $sp=New-Object Speech.Synthesis.SpeechSynthesizer; Rec 'INFO' 'voices' (($sp.GetInstalledVoices() | % { $_.VoiceInfo.Name }) -join '; ')
$sp.SetOutputToWaveFile("$BASE\speech.wav"); $sp.Speak('The quick brown fox jumps over the lazy dog.'); $sp.Dispose()
if($arch -eq 'arm64'){ Tidy }; Key @(0x1B); Start-Sleep 2; Shot 'desktop'

# ---- 1 clean install
Install $new 'clean'
Rec 'INFO' 'app exe machine type' "$(PE "$app\HyperWhisper.exe") core=$(PE "$app\hyperwhisper_core.dll") worker=$(PE "$app\whisper-worker\HyperWhisper.WhisperWorker.exe") engine=$(PE "$app\parakeet-engine\parakeet-engine.exe")"
[void](Onboard 'clean'); SaveLogs 'clean-onboarding'
$m=WaitWin HyperWhisper '^HyperWhisper$' 20; if(!$m){ $m=StartApp }
if($m){ [void][N]::MoveWindow($m.H,20,5,1000,400,$true); Start-Sleep 2; Dump $m.H 'main'; Shot 'main'; Check 'no Streaming in the window' (-not (Find $m.H '^(Live )?Streaming$' 'RadioButton|ListItem|Text')) }
$h=Get-Process HyperWhisper -EA SilentlyContinue; Check 'app running after first run' ([bool]$h)
if($m -and (Click $m.H '^Settings$' 5 'RadioButton')){ Start-Sleep 2; Dump $m.H 'settings'; Shot 'settings'; Check 'no Streaming in Settings' (-not (Find $m.H '^(Live )?Streaming$' 'RadioButton|ListItem|Text')); if(Click $m.H '^(Keyboard )?Shortcuts$' 5){ Start-Sleep 2; Dump $m.H 'shortcuts'; Shot 'shortcuts'; Check 'no Streaming in Shortcuts' (-not (Find $m.H '^(Live )?Streaming$' 'RadioButton|ListItem|Text')) }; [void](Click $m.H '^Home$' 5 'RadioButton') }
Dictate 'clean dictation'
# cancel
$b=Rows; [void](Pad); Toggle; Start-Sleep 2; Play; Key @(0x1B); Start-Sleep 2; Shot 'cancel-esc'; Start-Sleep 6; Shot 'cancel-after'; $a=Rows
Rec 'INFO' 'cancel rows' "before=$b after=$a last=$((Sql 'select Status,Text,FailedReason from Transcripts order by Date desc limit 1') | ConvertTo-Json -Compress)"
Check 'cancel with Esc pastes nothing' (-not (PadText (Wins notepad | Select -First 1)))
Dictate 'dictation after cancel'
# old streaming hotkey
$b=Rows; $l0=(LogTxt).Length; Key @(0x11,0x10,0x20); Start-Sleep 5; Shot 'old-streaming-hotkey'; $d=(LogTxt).Substring($l0); Check 'old streaming hotkey does nothing' ((Rows) -eq $b -and $d -notmatch 'Recording') ($d -replace "`r?`n",' / ')
# repeated starts
$b=Rows; $w=Pad; 1..5 | % { $x=Rows; Toggle; Start-Sleep 1; Play; Start-Sleep 1; Toggle; [void](WaitIdle $x 45); Start-Sleep 3 }; $t=PadText $w; Shot 'five-in-a-row'; $c=[regex]::Matches($t,'quick brown fox').Count; Check 'five recordings in a row' ($c -eq 5 -and (Rows) -eq $b+5) "pasted=$c rows=+$((Rows)-$b)"
# offline
New-NetFirewallRule -DisplayName hw753 -Direction Outbound -Program "$app\HyperWhisper.exe" -Action Block | Out-Null; New-NetFirewallRule -DisplayName hw753b -Direction Outbound -Program "$app\whisper-worker\HyperWhisper.WhisperWorker.exe" -Action Block | Out-Null
Quit; $m=StartApp; Start-Sleep 6; Dictate 'offline dictation'; Remove-NetFirewallRule -DisplayName hw753,hw753b
# restart keeps things
$r0=Rows; $s0=Get-Content $set -Raw; Quit; [void](StartApp); Start-Sleep 5; Check 'restart keeps history, no second onboarding' ((Rows) -eq $r0 -and -not (Wins HyperWhisper | ? T -match 'Set up')) "rows=$r0"; Shot 'restart'
SaveLogs 'clean'
# uninstall
$u=Unins | Select -First 1; $ux=($u.UninstallString -replace '"',''); Start-Process $ux -ArgumentList '/VERYSILENT','/NORESTART'; Start-Sleep 8; Shot 'uninstall-prompt'
$q=[N]::Wins() | ? { $_ -match 'Uninstall' }; Rec 'INFO' 'uninstall windows' ($q -join '; '); Copy-Item "$data\Models" "$BASE\models" -Recurse -EA SilentlyContinue; if($q){ $uh=[IntPtr][int64](($q | Select -First 1) -split "`t")[0]; if(-not (Click $uh '^Yes$' 5)){ Key @(0x12,0x59) } }; Start-Sleep 12
Check 'uninstall removes the app' (-not (Test-Path "$app\HyperWhisper.exe") -and -not (Unins) -and -not (Get-Process HyperWhisper -EA SilentlyContinue)) "left in data: $((Get-ChildItem $data -EA SilentlyContinue | % Name) -join ', ')"
Check 'uninstall removes start with Windows' (-not (Get-ItemProperty HKCU:\Software\Microsoft\Windows\CurrentVersion\Run -EA SilentlyContinue).HyperWhisper)

$left=@('settings.json','settings.json.bak','settings.v2.json','kvstore.json','hyperwhisper.db','Models' | ? { Test-Path "$data\$_" }); Check 'uninstall with Yes removes all settings' ($left.Count -eq 0) "still there: $($left -join ', ')"
Install $new 'reinstall'; Start-Sleep 12; $o=[bool](Wins HyperWhisper | ? T -match 'Set up'); Shot 'reinstall'; Check 'reinstall after removing data starts fresh' $o "first-run screen shown=$o"; Quit
$u=Unins | Select -First 1; Start-Process ($u.UninstallString -replace '"','') -ArgumentList '/VERYSILENT','/NORESTART'; Start-Sleep 8; $q=[N]::Wins() | ? { $_ -match 'Uninstall' }; if($q){ $uh=[IntPtr][int64](($q | Select -First 1) -split "`t")[0]; [void](Click $uh '^Yes$' 5) }; Start-Sleep 10

# ---- 2 upgrade from the public 1.16.0
Quit; Remove-Item $data -Recurse -Force -EA SilentlyContinue; New-Item -ItemType Directory -Force $data | Out-Null; if(Test-Path "$BASE\models"){ Copy-Item "$BASE\models" "$data\Models" -Recurse }
Install "$BASE\old.exe" 'old'; [void](Onboard 'old'); [void](WaitWin HyperWhisper '^HyperWhisper$' 20)
Dictate 'dictation on 1.16.0'; SaveLogs 'old'; Quit
$j=Get-Content $set -Raw | ConvertFrom-Json; $jset=@{StreamingEnabled=$true;StreamingShortcut='Ctrl+Shift+Space';StreamingProvider='deepgram';StreamingLanguage='en';StreamingDeepgramModel='nova-3';StreamingCloudTier='fast';StreamingFastFormatting=$true;CancelShortcut='F9';ToggleShortcut='Ctrl+Alt';RemoveFillerWords=$true;TypingSpeedWPM=57}
foreach($x in $jset.Keys){ $j | Add-Member -NotePropertyName $x -NotePropertyValue $jset[$x] -Force }; [IO.File]::WriteAllText($set,($j | ConvertTo-Json -Depth 20))
[void](StartApp); Start-Sleep 6; Shot 'old-running'; $om=WaitWin HyperWhisper '^HyperWhisper$' 10; Rec 'INFO' 'control: 1.16.0 shows Streaming in the sidebar' "$([bool](Find $om.H '^(Live )?Streaming$' 'RadioButton'))"; $l0=(LogTxt).Length; Key @(0x11,0x10,0x20); Start-Sleep 3; Shot 'old-streaming-hotkey-1.16.0'; Rec 'INFO' 'control: streaming hotkey on 1.16.0' (((LogTxt).Substring($l0) -split "`r?`n" | ? { $_ -match 'SHORTCUT|tream' } | Select -First 4) -join ' / '); Key @(0x11,0x10,0x20); Start-Sleep 5; Copy-Item $set "$OUT\settings-before-upgrade.json"; $before=Get-Content $set -Raw | ConvertFrom-Json
$q1='select Id,Text from Transcripts order by Id'; $q2='select Id,Name,Language,Model,CloudProvider,LocalEngine from Modes order by Id'; $r1=Sql $q1 | ConvertTo-Json -Compress; $m1=Sql $q2 | ConvertTo-Json -Compress
Install $new 'upgrade'; $m=WaitWin HyperWhisper 'HyperWhisper' 40; Check 'app reopens by itself after the upgrade' ([bool]$m); if(!$m){ $m=StartApp }; Start-Sleep 8; Shot 'upgraded'
Check 'upgrade does not repeat onboarding' (-not (Wins HyperWhisper | ? T -match 'Set up'))
$r2=Sql $q1 | ConvertTo-Json -Compress; $m2=Sql $q2 | ConvertTo-Json -Compress; Check 'upgrade keeps history' ($r1 -eq $r2 -and $r1) $r2; Check 'upgrade keeps modes' ($m1 -eq $m2 -and $m1) $m2
if($m){ Dump $m.H 'upgraded'; Check 'no Streaming after upgrade' (-not (Find $m.H '^(Live )?Streaming$' 'RadioButton|ListItem|Text')) }
$b=Rows; Key @(0x11,0x10,0x20); Start-Sleep 5; Shot 'upgraded-old-hotkey'; Check 'old streaming hotkey dead after upgrade' ((Rows) -eq $b)
Dictate 'dictation after upgrade'
$b=Rows; [void](Pad); Toggle; Start-Sleep 2; Play; Key @(0x78); Start-Sleep 7; Shot 'upgraded-cancel-f9'; Check 'custom cancel key (F9) kept and works' (-not (PadText (Wins notepad | Select -First 1))) "rows before=$b after=$(Rows)"
$m=WaitWin HyperWhisper '^HyperWhisper$' 10; Get-Process notepad -EA SilentlyContinue | Stop-Process -Force
if($m -and (Click $m.H '^Settings$' 5 'RadioButton')){ Start-Sleep 2; $cb=Find $m.H '^Launch minimized' 'CheckBox'; if(!$cb){ $cb=@(Els $m.H | ? { $_.Current.ControlType.ProgrammaticName -match 'CheckBox' -and -not $_.Current.IsOffscreen })[1] }; if($cb){ ClickEl $cb; Start-Sleep 2; ClickEl $cb; Start-Sleep 2 }; Shot 'upgraded-settings' }
Quit; [void](StartApp); Start-Sleep 6; $after=Get-Content $set -Raw | ConvertFrom-Json; $diff=foreach($p in $before.PSObject.Properties){ $n=$after.($p.Name); if(($p.Value | ConvertTo-Json -Compress -Depth 9) -ne ($n | ConvertTo-Json -Compress -Depth 9)){ "$($p.Name): $($p.Value | ConvertTo-Json -Compress -Depth 9) -> $($n | ConvertTo-Json -Compress -Depth 9)" } }
Rec 'INFO' 'settings changed by the upgrade' ($diff -join '; '); Check 'old streaming settings removed on first save' (-not ($after.PSObject.Properties.Name -match '^Streaming')) (($after.PSObject.Properties.Name -match '^Streaming') -join ','); Check 'my settings kept' ($after.CancelShortcut -eq 'F9' -and $after.TypingSpeedWPM -eq 57 -and $after.RemoveFillerWords -eq $true)
Copy-Item $set "$OUT\settings-after-upgrade.json"
# microphone switched off for the whole machine
Quit; Set-ItemProperty "$k\NonPackaged" Value 'Deny'; Start-Sleep 2; [void](StartApp); Start-Sleep 5; [void](Pad); $l0=(LogTxt).Length; Toggle; Start-Sleep 3; Shot 'mic-off-in-windows'; $d=(LogTxt).Substring($l0); Rec 'INFO' 'microphone turned off in Windows privacy' (($d -split "`r?`n" | ? { $_ -match 'ERROR|Toast|privacy|denied' }) -join ' / '); Toggle; Start-Sleep 2; Set-ItemProperty "$k\NonPackaged" Value 'Allow'
; SaveLogs 'upgraded'; Shot 'end'; Quit
Get-WinEvent -FilterHashtable @{LogName='Application';ProviderName='Application Error','.NET Runtime'} -EA SilentlyContinue | ? Message -match 'HyperWhisper' | % { Rec 'INFO' 'crash event' ($_.Message.Substring(0,[Math]::Min(400,$_.Message.Length)) -replace "`r?`n",' / ') }
Rec 'INFO' 'done'
exit 0
