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
function Pad{ Get-Process notepad -EA SilentlyContinue | Stop-Process -Force; Start-Sleep 1; $f="$BASE\pad-$(Get-Date -f HHmmssfff).txt"; $script:padf=$f; [IO.File]::WriteAllText($f,''); Start-Process notepad $f; $w=WaitWin notepad ([IO.Path]::GetFileNameWithoutExtension($f)) 25; if($w){ [void][N]::MoveWindow($w.H,20,420,900,320,$true); Start-Sleep 1; ClickXY 420 600 }; $w }
function PadText($w){ if(!$w){ return '<no notepad>' }; Key @(0x11,0x53); Start-Sleep -Milliseconds 900; try{ [IO.File]::ReadAllText($script:padf) }catch{ "<unreadable $_>" } }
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


# ---- helpers for this round
function Uninst($ans,$n){ Get-Process notepad -EA SilentlyContinue | Stop-Process -Force; $u=Unins | Select -First 1; Start-Process ($u.UninstallString -replace '"','') -ArgumentList '/VERYSILENT','/NORESTART'; Start-Sleep 8; Shot "$n-prompt"
  $q=[N]::Wins() | ? { $_ -match 'Uninstall' }; if($q){ $uh=[IntPtr][int64](($q | Select -First 1) -split "`t")[0]; if(-not (Click $uh "^$ans$" 5)){ Rec 'FAIL' "$n answer" "could not click $ans" } } else { Rec 'FAIL' "$n prompt" 'no question shown' }; Start-Sleep 12
  Check "$n removes the app" (-not (Test-Path "$app\HyperWhisper.exe") -and -not (Unins)) "left in app data: $((Get-ChildItem $data -EA SilentlyContinue | % Name) -join ', ')" }
function Hashes($names){ $o=@{}; foreach($x in $names){ $p=if([IO.Path]::IsPathRooted($x)){$x}else{"$data\$x"}; $o[$x]=if(Test-Path $p){ (Get-FileHash $p).Hash } else { 'missing' } }; $o }
function SameHashes($a,$b){ -not ($a.Keys | ? { $a[$_] -ne $b[$_] -or $a[$_] -eq 'missing' }) }
function SetupShown{ [bool](Wins HyperWhisper | ? T -match 'Set up') }
function Seed($h){ $j=Get-Content $set -Raw | ConvertFrom-Json; foreach($x in $h.Keys){ $j | Add-Member -NotePropertyName $x -NotePropertyValue $h[$x] -Force }; [IO.File]::WriteAllText($set,($j | ConvertTo-Json -Depth 20)) }
function Cfg{ $f=if(Test-Path "$set"){ Get-Content $set -Raw | ConvertFrom-Json }; "cancel=$($f.CancelShortcut) wpm=$($f.TypingSpeedWPM)" }
function Flip{ # a real settings change in the app, so it saves
  $m=WaitWin HyperWhisper '^HyperWhisper$' 10; if($m -and (Click $m.H '^Settings$' 5 'RadioButton')){ Start-Sleep 2; $cb=@(Els $m.H | ? { $_.Current.ControlType.ProgrammaticName -match 'CheckBox' -and -not $_.Current.IsOffscreen })[1]; if($cb){ ClickEl $cb; Start-Sleep 2; ClickEl $cb; Start-Sleep 2 }; [void](Click $m.H '^Home$' 5 'RadioButton') } }
function ToastText{ (Wins HyperWhisper | % { Els $_.H } | % { try{ $_.Current.Name }catch{} } | ? { $_ -match 'permission denied|Failed to start|sent no audio|Open Settings' } | Select -Unique) -join ' | ' }
function Denied($n){ $w=Pad; $b=Rows; $l0=(LogTxt).Length; Toggle; Start-Sleep 2; $t=ToastText; Shot "$n-start"
  if(-not $t){ Play; Toggle; for($i=0;$i -lt 20 -and -not $t;$i++){ Start-Sleep 1; $t=ToastText }; Shot "$n-stopped" }
  $d=((LogTxt).Substring($l0) -split "`r?`n" | ? { $_ -match 'ERROR|WARN|Toast|completed|no audio|Audio captured|peak|silen' }) -join ' / '
  Check "$n toast explains the block" ($t -match 'Microphone permission denied') "toast='$t' notepad='$(PadText $w)' log=$d"
  $k0=@([N]::Wins()); $hit=$false; foreach($x in Wins HyperWhisper){ $e=Find $x.H '^Open Settings$'; if($e){ ClickEl $e; $hit=$true; break } }
  if(-not $hit){ foreach($x in Wins HyperWhisper){ foreach($e in (Els $x.H)){ try{ if($e.Current.ControlType.ProgrammaticName -match 'Button' -and $x.T -notmatch '^HyperWhisper$'){ ClickEl $e; $hit=$true; break } }catch{} }; if($hit){break} } }
  Start-Sleep 7; Shot "$n-settings-page"; $sw=[N]::Wins() | ? { $_ -match "`tSettings$" }; $txt=''; if($sw){ $txt=(Els ([IntPtr][int64](($sw | Select -First 1) -split "`t")[0]) | % { try{$_.Current.Name}catch{} } | ? { $_ -match 'icrophone' } | Select -Unique -First 6) -join ' | ' }
  Check "$n button opens the Windows microphone page" ($txt -match 'icrophone') "clicked=$hit page='$txt'"; Get-Process SystemSettings -EA SilentlyContinue | Stop-Process -Force; Start-Sleep 1 }

# ---- 1 clean install
Install $new 'clean'
Rec 'INFO' 'app exe machine type' "$(PE "$app\HyperWhisper.exe") core=$(PE "$app\hyperwhisper_core.dll")"
[void](Onboard 'clean'); Dictate 'clean dictation'; Quit
Seed @{CancelShortcut='F9';TypingSpeedWPM=57}; [void](StartApp); Start-Sleep 5; Flip; Rec 'INFO' 'my settings before' (Cfg); $rows0=Rows; $q1='select Id,Text from Transcripts order by Id'; $h1=Sql $q1 | ConvertTo-Json -Compress; Quit
Copy-Item "$data\Models" "$BASE\models" -Recurse -EA SilentlyContinue
$recs=@(Get-ChildItem "$env:USERPROFILE\Documents\HyperWhisper\recordings" -Recurse -File -EA SilentlyContinue | % FullName); Rec 'INFO' 'recordings on disk' "$($recs.Count)"
$names='settings.json','settings.json.bak','settings.v2.json','kvstore.json','hyperwhisper.db'; $a=Hashes $names

# ---- 2 uninstall, keep my data
Uninst 'No' 'keep data'; $b=Hashes $names; Check 'keep data: every settings file is byte for byte the same' (SameHashes $a $b) (($names | % { "$_=$($b[$_].Substring(0,7))" }) -join ' ')
Install $new 'reinstall after keep'; [void](WaitWin HyperWhisper 'HyperWhisper' 40); Start-Sleep 6; Shot 'keep-reinstalled'; Check 'keep data: no first-run setup' (-not (SetupShown)); Check 'keep data: my settings are back' ((Cfg) -eq 'cancel=F9 wpm=57') (Cfg); Check 'keep data: history is back' ((Sql $q1 | ConvertTo-Json -Compress) -eq $h1) "$(Rows) of $rows0"
Dictate 'dictation after keep'; Quit

# ---- 3 uninstall, remove everything
New-Item -ItemType Directory -Force "$data\Audio","$data\recordings","$data\Temp" | Out-Null
$keep="$data\Audio\old-recording.wav","$data\recordings\old-recording.wav","$data\my-recording.wav","$data\my-notes.txt","$data\Temp\my-recording.wav"; foreach($x in $keep){ Copy-Item "$BASE\speech.wav" $x }
foreach($x in 'settings.json.damaged','settings.json.tmp','settings.v2.json.tmp','kvstore.json.tmp','pending-history.json','pending-history.json.unreadable','local-api.json','local-api-token.bin','muffle-restore.json','local-llm-gpu-load.sentinel','local-llm-gpu-load-crashes.json','device_id','license.json','Temp\onboarding-sample-1.wav'){ if(-not (Test-Path "$data\$x")){ Set-Content "$data\$x" 'fixture' } }
Set-ItemProperty "$data\settings.v2.json" IsReadOnly $true; Set-ItemProperty "$data\settings.json.damaged" IsReadOnly $true
$recs=@(Get-ChildItem "$env:USERPROFILE\Documents\HyperWhisper\recordings" -Recurse -File -EA SilentlyContinue | % FullName); $k0=Hashes ($keep+$recs)
Uninst 'Yes' 'remove data'; $left=@(Get-ChildItem $data -Recurse -File -EA SilentlyContinue | % FullName); $extra=@($left | ? { $keep -notcontains $_ })
Check 'remove data: nothing of the app is left' ($extra.Count -eq 0) "extra: $($extra -join ', ')"; Check 'remove data: recordings and my own files are untouched' (SameHashes $k0 (Hashes ($keep+$recs))) "$($keep.Count) in app data, $($recs.Count) in Documents"
if(Test-Path "$BASE\models"){ New-Item -ItemType Directory -Force "$data\Models" | Out-Null; Copy-Item "$BASE\models\*" "$data\Models" -Recurse }
Install $new 'reinstall after remove'; [void](WaitWin HyperWhisper 'Set up' 30); Start-Sleep 2; Shot 'remove-reinstalled'; Check 'remove data: reinstall starts with first-run setup' (SetupShown)
[void](Onboard 'fresh'); Check 'remove data: old settings are gone' ((Cfg) -ne 'cancel=F9 wpm=57') (Cfg); Check 'remove data: old history is gone' ((Rows) -eq 0) "rows=$(Rows)"
Dictate 'dictation after remove'

# ---- 4 microphone blocked in Windows
function Switch3($which,$want,$n){ # flip a real switch on the Windows microphone privacy page
  Start-Process 'ms-settings:privacy-microphone'; Start-Sleep 7; $sw=[N]::Wins() | ? { $_ -match "`tSettings$" } | Select -First 1; $was='none'; $now='none'
  if($sw){ $hs=[IntPtr][int64]($sw -split "`t")[0]; for($i=0;$i -lt 10;$i++){ $tg=Find $hs "Microphone_${which}Global_ToggleSwitch"; if($tg){break}; Start-Sleep 1 }
    if($tg){ $tp=$tg.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern); $was="$($tp.Current.ToggleState)"; if($was -ne $want){ $tp.Toggle() }; Start-Sleep 3; $now="$($tp.Current.ToggleState)" } ; Shot "$n-switch-$want" }
  $rv="all=$((Get-ItemProperty $k -EA SilentlyContinue).Value) desktop=$((Get-ItemProperty "$k\NonPackaged" -EA SilentlyContinue).Value) device=$((Get-ItemProperty $k2 -EA SilentlyContinue).Value)"
  Check "$n switch is $want" ($now -eq $want) "was=$was now=$now registry $rv"; Get-Process SystemSettings -EA SilentlyContinue | Stop-Process -Force; Start-Sleep 2 }
Switch3 'Classic' 'Off' 'desktop apps'; Denied 'desktop apps blocked'
Quit; [void](StartApp); Start-Sleep 5; Denied 'desktop apps blocked, app restarted'
Switch3 'Classic' 'On' 'desktop apps'; Dictate 'desktop apps allowed again'
Switch3 'User' 'Off' 'all apps'; Denied 'all apps blocked'; Switch3 'User' 'On' 'all apps'; Dictate 'all apps allowed again'
Switch3 'System' 'Off' 'whole device'; Denied 'whole device blocked'; Switch3 'System' 'On' 'whole device'
Dictate 'whole device allowed again'; SaveLogs 'clean'; Quit; Uninst 'Yes' 'second remove'

# ---- 5 control: the public 1.16.0 has the uninstall bug
function Fresh{ Quit; Remove-Item $data -Recurse -Force -EA SilentlyContinue; New-Item -ItemType Directory -Force $data | Out-Null; if(Test-Path "$BASE\models"){ Copy-Item "$BASE\models" "$data\Models" -Recurse } }
$mine=@{StreamingEnabled=$true;StreamingShortcut='Ctrl+Shift+Space';StreamingProvider='deepgram';CancelShortcut='F9';TypingSpeedWPM=57}
Fresh; Install "$BASE\old.exe" 'old'; [void](Onboard 'old'); Quit; Seed $mine; [void](StartApp); Start-Sleep 5; Flip; Quit; Uninst 'Yes' 'control 1.16.0'
Install "$BASE\old.exe" 'control reinstall'; Start-Sleep 12; Shot 'control-reinstalled'; Rec 'INFO' 'control: 1.16.0 after remove and reinstall' "setup shown=$(SetupShown) $(Cfg)"; Quit

# ---- 6 upgrade from 1.16.0, then keep, then remove
Fresh; Install "$BASE\old.exe" 'old again'; [void](Onboard 'old2'); Dictate 'dictation on 1.16.0'; Quit; Seed $mine; [void](StartApp); Start-Sleep 5; $h1=Sql $q1 | ConvertTo-Json -Compress
Install $new 'upgrade'; [void](WaitWin HyperWhisper 'HyperWhisper' 40); Start-Sleep 8; Shot 'upgraded'; Check 'upgrade: no first-run setup' (-not (SetupShown)); Check 'upgrade: history kept' ($h1 -and (Sql $q1 | ConvertTo-Json -Compress) -eq $h1) $h1; Flip; Check 'upgrade: my settings kept' ((Cfg) -eq 'cancel=F9 wpm=57') (Cfg)
Dictate 'dictation after upgrade'; $h1=Sql $q1 | ConvertTo-Json -Compress; Quit; $a=Hashes $names; Uninst 'No' 'upgraded, keep data'; Check 'upgraded, keep data: files unchanged' (SameHashes $a (Hashes $names))
Install $new 'reinstall after upgrade and keep'; [void](WaitWin HyperWhisper 'HyperWhisper' 40); Start-Sleep 6; Check 'upgraded, keep data: settings and history back' ((Cfg) -eq 'cancel=F9 wpm=57' -and (Sql $q1 | ConvertTo-Json -Compress) -eq $h1 -and -not (SetupShown)) (Cfg); Quit
Uninst 'Yes' 'upgraded, remove data'; Check 'upgraded, remove data: nothing left' (@(Get-ChildItem $data -Recurse -File -EA SilentlyContinue).Count -eq 0) "folder still there=$(Test-Path $data)"
Install $new 'reinstall after upgrade and remove'; [void](WaitWin HyperWhisper 'Set up' 30); Start-Sleep 2; Shot 'upgraded-remove-reinstalled'; Check 'upgraded, remove data: reinstall starts with first-run setup' (SetupShown); SaveLogs 'upgraded'; Quit
Get-WinEvent -FilterHashtable @{LogName='Application';ProviderName='Application Error','.NET Runtime'} -EA SilentlyContinue | ? Message -match 'HyperWhisper' | % { Rec 'INFO' 'crash event' ($_.Message.Substring(0,[Math]::Min(400,$_.Message.Length)) -replace "`r?`n",' / ') }
Rec 'INFO' 'done'
exit 0
