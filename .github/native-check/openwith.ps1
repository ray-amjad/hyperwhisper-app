# ASCII only (Windows PowerShell 5.1). Every check writes PASS/FAIL/INFO to results.txt.
$ErrorActionPreference='Continue'; $ProgressPreference='SilentlyContinue'
$BASE='C:\hw753'; $OUT="$BASE\out"; $SH="$OUT\shots"; New-Item -ItemType Directory -Force $SH | Out-Null
$arch=$env:ARCH; $repo=(Get-Location).Path; $here="$repo\.github\native-check"
$new="$repo\app\windows-installers\HyperWhisper-$($env:TESTVER)-$arch-Setup.exe"
$data="$env:LOCALAPPDATA\HyperWhisper"; $app="$env:LOCALAPPDATA\Programs\HyperWhisper"
$db="$data\hyperwhisper.db"; $set="$data\settings.json"
function Rec($s,$n,$d=''){ $l="{0:HH:mm:ss} {1,-4} {2} | {3}" -f (Get-Date),$s,$n,$d; Write-Host $l; Add-Content "$OUT\results.txt" $l }
function Check($n,$ok,$d=''){ if($ok){Rec 'PASS' $n $d}else{Rec 'FAIL' $n $d} }
Add-Type -AssemblyName WindowsBase,UIAutomationClient,UIAutomationTypes,System.Windows.Forms,System.Drawing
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


Add-Type @"
using System; using System.Text; using System.Runtime.InteropServices;
public static class Q {
 [DllImport("shlwapi.dll",CharSet=CharSet.Unicode)] public static extern int AssocQueryStringW(int f,int s,string a,string e,StringBuilder o,ref uint n);
 public static string A(int s,string a){uint n=1024;var b=new StringBuilder(1024);int r=AssocQueryStringW(0,s,a,"open",b,ref n);return r==0?b.ToString():"none(0x"+r.ToString("x")+")";}
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h,StringBuilder b,int n);
 [DllImport("user32.dll")] public static extern IntPtr SendMessageW(IntPtr h,uint m,IntPtr w,IntPtr l);
 [DllImport("user32.dll")] public static extern int GetMenuItemCount(IntPtr m);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetMenuStringW(IntPtr m,uint i,StringBuilder b,int n,uint f);
 public struct R{public int L,T,Rt,B;}
 [DllImport("user32.dll")] public static extern bool GetMenuItemRect(IntPtr h,IntPtr m,uint i,out R r);
 public static string[] Menu(IntPtr h){var o=new System.Collections.Generic.List<string>();var m=SendMessageW(h,0x1E1,IntPtr.Zero,IntPtr.Zero);int c=GetMenuItemCount(m);for(uint i=0;i<c;i++){var b=new StringBuilder(512);GetMenuStringW(m,i,b,512,0x400);R r;if(!GetMenuItemRect(IntPtr.Zero,m,i,out r))GetMenuItemRect(h,m,i,out r);o.Add(b.ToString().Replace("&","").Split('\t')[0]+"\t"+r.L+"\t"+r.T+"\t"+(r.Rt-r.L)+"\t"+(r.B-r.T));}return o.ToArray();}
 public static string Cls(IntPtr h){var b=new StringBuilder(256);GetClassNameW(h,b,256);return b.ToString();}
}
"@
Add-Type @"
using System; using System.Collections.Generic; using System.Runtime.InteropServices;
[ComImport,Guid("F04061AC-1659-4a3f-A954-775AA57FC083"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] public interface IAH { [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string s); [PreserveSig] int GetUIName([MarshalAs(UnmanagedType.LPWStr)] out string s); [PreserveSig] int GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] out string s,out int i); [PreserveSig] int IsRecommended(); }
[ComImport,Guid("973810ae-9599-4b88-9e4d-6ee98c9552da"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] public interface IEAH { [PreserveSig] int Next(int n,out IAH h,out int f); }
public static class AH {
 [DllImport("shell32.dll",CharSet=CharSet.Unicode)] static extern int SHAssocEnumHandlers(string e,int f,out IEAH o);
 [DllImport("shell32.dll")] public static extern void SHChangeNotify(int e,uint f,IntPtr a,IntPtr b);
 public static string List(string e){var l=new List<string>();IEAH o;if(SHAssocEnumHandlers(e,0,out o)!=0)return "error";while(true){IAH h;int f;if(o.Next(1,out h,out f)!=0||f==0)break;string u;h.GetUIName(out u);l.Add(u+(h.IsRecommended()==0?" [recommended]":" [other]"));}return string.Join("; ",l.ToArray());}
}
"@
$exts='.wav','.mp3','.m4a'
function Handlers($n){ foreach($e in $exts){ Rec 'INFO' "$n Windows handler list $e" ([AH]::List($e)) } }
$TYPES=@(@('wav','Team meeting note.wav',@('library','Tuesday')),@('mp3','Shopping list.mp3',@('oranges','bread')),@('m4a','River walk story.m4a',@('river','bridge')))
function Listed($tag,$want){ foreach($x in $TYPES){ $n=OpenMenu $x[1] 'modern'; Shot "$tag-$($x[0])-submenu"; NoMenu; $l=[bool]($n -contains 'HyperWhisper'); $d="menu=$script:menu listed=$l [$($n -join '; ')]"; if($null -eq $want){ Rec 'INFO' "$tag $($x[0]) submenu" $d }else{ Check "$tag $($x[0]) submenu listed=$want" ($n -and $l -eq $want) $d } } }
function WinList{ [N]::Wins() | % { $p=$_ -split "`t",3; $h=[IntPtr][int64]$p[0]; [pscustomobject]@{H=$h;P=[int]$p[1];T=$p[2];C=[Q]::Cls($h)} } }
function RightXY($x,$y){ [void][N]::SetCursorPos([int]$x,[int]$y); Start-Sleep -Milliseconds 300; [N]::mouse_event(8,0,0,0,0); Start-Sleep -Milliseconds 80; [N]::mouse_event(16,0,0,0,0); Start-Sleep -Milliseconds 1500 }
function Defaults($n){ $o=foreach($e in $exts){ $u=Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\$e\UserChoice" -EA SilentlyContinue
    $ul=Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\$e\UserChoiceLatest\ProgId" -EA SilentlyContinue
    "$e UserChoice=$($u.ProgId) hash=$($u.Hash) UserChoiceLatest=$($ul.ProgId) HKCR=$((Get-ItemProperty "Registry::HKEY_CLASSES_ROOT\$e" -EA SilentlyContinue).'(default)') effective-progid=$([Q]::A(20,$e)) effective-exe=$([Q]::A(2,$e)) friendly=$([Q]::A(4,$e))" }
  $o | Set-Content "$OUT\defaults-$n.txt"; $o | % { Rec 'INFO' "defaults $n" $_ }; $o -join "`n" }
function RegQ($k){ if(Test-Path "Registry::$k"){ (& reg.exe query $k /s | Out-String).Trim() }else{ "$k absent" } }
function RegDump($n){ $o=foreach($root in 'HKEY_CURRENT_USER','HKEY_LOCAL_MACHINE'){ RegQ "$root\Software\Classes\Applications\HyperWhisper.exe"; RegQ "$root\Software\Classes\HyperWhisper.AudioFile"; foreach($e in '.wav','.mp3','.m4a'){ RegQ "$root\Software\Classes\$e" } }; foreach($e in '.wav','.mp3','.m4a'){ RegQ "HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\$e" }; Set-Content "$OUT\registry-$n.txt" ($o -join "`r`n`r`n"); $o -join "`n" }
function ExtKeys{ $(foreach($r in 'HKEY_CURRENT_USER','HKEY_LOCAL_MACHINE'){ foreach($e in '.wav','.mp3','.m4a'){ RegQ "$r\Software\Classes\$e" } }) -join "`n" }
function MinOthers{ foreach($w in WinList){ if($w.T -and $w.C -notmatch 'CabinetWClass|Shell_|Progman|WorkerW|Windows.UI.Core|ApplicationFrame' -and $w.T -match 'hosted-compute|HyperWhisper|provisioner|cmd|powershell|agent|Media|Player|Clipchamp|Settings'){ [void][N]::ShowWindow($w.H,6) } }; Start-Sleep -Milliseconds 700 }
function Folder{ # one real Explorer window on the clip folder, in front
  $x=WinList | ? C -eq 'CabinetWClass' | Select -First 1
  if(-not $x){ Start-Process explorer.exe "`"$CLIPS`""; for($i=0;$i -lt 40 -and -not $x;$i++){ Start-Sleep -Milliseconds 500; $x=WinList | ? C -eq 'CabinetWClass' | Select -First 1 }; Start-Sleep 3 }
  if(-not $x){ Rec 'INFO' 'explorer window' 'none'; return }
  MinOthers; [void][N]::ShowWindow($x.H,9); [void][N]::MoveWindow($x.H,0,0,1000,620,$true); Start-Sleep 1; $x }
function Shell{ $ids=@(Get-Process explorer | % Id); WinList | ? { $ids -contains $_.P -and $_.C -notmatch 'Progman|WorkerW|Shell_|CabinetWClass|32768' } }
function Classic{ foreach($w in (WinList | ? C -eq '#32768')){ foreach($l in [Q]::Menu($w.H)){ $p=$l -split "`t"; if($p[0]){ [pscustomobject]@{Current=[pscustomobject]@{Name=$p[0];BoundingRectangle=(New-Object Windows.Rect ([double]$p[1]),([double]$p[2]),([double]$p[3]),([double]$p[4]))}} } } } }
function MenuItem($rx){ $c=Classic | ? { $_.Current.Name -match $rx } | Select -First 1; if($c){ return $c }; # menus only: popup windows, never the folder window
  foreach($w in Shell){ foreach($e in (Els $w.H)){ try{ $c=$e.Current; if($c.Name -match $rx -and -not $c.IsOffscreen -and $c.BoundingRectangle.Width -gt 5 -and $c.ControlType.ProgrammaticName -match 'MenuItem|ListItem|Button'){ return $e } }catch{} } } }
function WaitItem($rx,$sec=8){ for($i=0;$i -lt $sec*2;$i++){ $e=MenuItem $rx; if($e){ return $e }; Start-Sleep -Milliseconds 500 } }
function MenuNames{ $n=@(Classic | % { $_.Current.Name }); $n+=foreach($w in Shell){ foreach($e in (Els $w.H)){ try{ $c=$e.Current; if($c.ControlType.ProgrammaticName -match 'MenuItem' -and $c.Name){ $c.Name } }catch{} } }; @($n | Select -Unique) }
function DumpMenus($n){ $i=0; $cl=Classic | % { "$($_.Current.Name)`t$($_.Current.BoundingRectangle)" }; if($cl){ Set-Content "$OUT\tree-$n-classic.txt" $cl }; foreach($w in Shell){ $i++; Dump $w.H "$n-$i-$($w.C -replace '[^A-Za-z0-9]','')" } }
function NoMenu{ 1..3 | % { Key @(0x1B); Start-Sleep -Milliseconds 250 } }
function OpenMenu($file,$kind){ for($try=0;$try -lt 4;$try++){ $n=OpenMenu1 $file $kind; if($n){ return ,@($n) }; NoMenu; Start-Sleep 1 } }
function OpenMenu1($file,$kind){ # right-click the file, get to the Open with list; returns names listed
  $x=Folder; if(!$x){ return $null }; NoMenu; $base=[IO.Path]::GetFileNameWithoutExtension($file); $it=$null
  for($i=0;$i -lt 20 -and -not $it;$i++){ $it=Find $x.H ('^'+[regex]::Escape($base)+'(\.\w+)?$') 'ListItem'; if(!$it){ Start-Sleep -Milliseconds 500 } }
  if(!$it){ Rec 'INFO' 'file not seen in Explorer' $file; Dump $x.H "nofile-$base"; Shot 'nofile'; return $null }
  $r=$it.Current.BoundingRectangle; $cx=$r.X+[Math]::Min(70,$r.Width/2); $cy=$r.Y+$r.Height/2
  RightXY $cx $cy
  $script:menu='none'; $ow=WaitItem '^Open with(\.\.\.)?$' 6; $classic=[bool](WinList | ? C -eq '#32768')
  $script:menu=if($classic){'classic'}else{'modern'}
  if($kind -eq 'classic' -and -not $classic){ $m=WaitItem '^Show more options' 4; if($m){ ClickEl $m; Start-Sleep 2; $ow=WaitItem '^Open with(\.\.\.)?$' 6; if(WinList | ? C -eq '#32768'){ $script:menu='classic (Show more options)' } } }
  if(!$ow){ Rec 'INFO' 'no Open with in the menu' ((MenuNames) -join '; '); DumpMenus "nomenu-$base"; Shot 'nomenu'; return $null }
  $before=MenuNames; $script:owr=$ow.Current.BoundingRectangle; ClickEl $ow; [void](WaitItem '^Choose another app$' 4); Start-Sleep -Milliseconds 600; @(MenuNames | ? { $before -notcontains $_ }) }
function Events($since){ @(Get-WinEvent -FilterHashtable @{LogName='Security';Id=4688;StartTime=$since} -EA SilentlyContinue | Sort TimeCreated | % { $x=([xml]$_.ToXml()).Event.EventData.Data; $d=@{}; foreach($i in $x){ $d[$i.Name]=$i.'#text' }; [pscustomobject]@{T=$_.TimeCreated;Exe=$d.NewProcessName;Cmd=$d.CommandLine;Parent=$d.ParentProcessName;Id=[Convert]::ToInt32($d.NewProcessId,16)} }) }
function At($x,$y){ try{ ([Windows.Automation.AutomationElement]::FromPoint((New-Object Windows.Point $x,$y))).Current.Name }catch{ '' } }
function Chooser{ # the app chooser is not in EnumWindows: read the button under its fixed place
  foreach($pt in @(614,666),@(614,650),@(614,680)){ if((At $pt[0] $pt[1]) -match '^Just once$'){ return $pt } } }
function Dbl($label,$file,$answer='',$want='player'){ # a real double-click; what opened, and was it us
  Get-Process Microsoft.Media.Player,wmplayer,setup_wm,OpenWith -EA SilentlyContinue | Stop-Process -Force -EA SilentlyContinue; Start-Sleep 2
  $x=Folder; NoMenu; $base=[IO.Path]::GetFileNameWithoutExtension($file); $it=$null; for($i=0;$i -lt 20 -and -not $it;$i++){ $it=Find $x.H ('^'+[regex]::Escape($base)+'(\.\w+)?$') 'ListItem'; if(!$it){ Start-Sleep -Milliseconds 500 } }
  if(!$it){ Rec 'FAIL' "$label double-click" 'file not seen'; return }
  $r=$it.Current.BoundingRectangle; $w0=@(WinList | % { "$($_.H)" }); $rw=if(Test-Path $db){ Rows }else{ 0 }; $t0=Get-Date
  [void][N]::SetCursorPos([int]($r.X+[Math]::Min(70,$r.Width/2)),[int]($r.Y+$r.Height/2)); Start-Sleep -Milliseconds 300; foreach($q in 1,2){ [N]::mouse_event(2,0,0,0,0); Start-Sleep -Milliseconds 40; [N]::mouse_event(4,0,0,0,0); Start-Sleep -Milliseconds 90 }
  Start-Sleep 7; Shot "$label-dbl"; $c=Chooser; $ask=[bool](Events $t0.AddSeconds(-1) | ? { $_.Exe -match '\\OpenWith\.exe$' }); $done=''
  if($c -or $ask){ if($answer -eq 'esc'){ Key @(0x1B); $done='pressed Esc' }elseif($answer){ $pt=if($c){$c}else{@(614,666)}; $bx=if($answer -eq 'Always'){411}else{$pt[0]}; $done="clicked '$(At $bx $pt[1])'"; ClickXY $bx $pt[1] }; Start-Sleep 7; Shot "$label-dbl-answered" }
  $s=WinList | ? { $_.T -and (Get-Process -Id $_.P -EA SilentlyContinue).ProcessName -eq 'setup_wm' } | Select -First 1
  if($s){ Dump $s.H "wmp-first-run"; [void](Click $s.H '^Recommended settings' 5); [void](Click $s.H '^Finish' 5); Start-Sleep 6; $done+=' finished the player first-run page'; Shot "$label-dbl-firstrun" }
  $nw=(WinList | ? { $w0 -notcontains "$($_.H)" -and $_.T } | % { "$($_.T) [$((Get-Process -Id $_.P -EA SilentlyContinue).ProcessName)]" }) -join '; '
  $ev=Events $t0.AddSeconds(-1); $pl=$ev | ? { $_.Exe -match '\\(Microsoft\.Media\.Player|wmplayer)\.exe$' }; $us=$ev | ? { $_.Exe -match '\\HyperWhisper\.exe$' }; $rn=if(Test-Path $db){ Rows }else{ 0 }
  $d="chooser shown=$([bool]($c -or $ask)) $done; player started=$([bool]$pl); HyperWhisper started=$(@($us).Count) new rows=$($rn-$rw); new windows: $nw"
  if($want -eq 'info'){ Rec 'INFO' "$label double-click" $d }else{ Check "$label double-click opens the default straight away" ([bool]$pl -and -not $us -and $rn -eq $rw -and -not $c -and -not $ask) $d }
  Check "$label double-click never starts HyperWhisper" (-not $us -and $rn -eq $rw) ''
  Get-Process Microsoft.Media.Player,wmplayer,setup_wm,OpenWith -EA SilentlyContinue | Stop-Process -Force -EA SilentlyContinue; Start-Sleep 1 }
function Uninst($n){ $u=Unins | Select -First 1; $p=Start-Process ($u.UninstallString -replace '"','') -ArgumentList '/VERYSILENT','/NORESTART' -PassThru; Start-Sleep 8; Shot "$n-uninstall-prompt"
  $q=[N]::Wins() | ? { $_ -match 'Uninstall' }; if($q){ [void](Click ([IntPtr][int64](($q | Select -First 1) -split "`t")[0]) '^Yes$' 5) }; Start-Sleep 12
  Check "$n uninstall removes the app" (-not (Test-Path "$app\HyperWhisper.exe") -and -not (Unins)) }
function Gone($n){ $k=foreach($h in 'HKCU:','HKLM:'){ foreach($x in 'Applications\HyperWhisper.exe','HyperWhisper.AudioFile'){ if(Test-Path "$h\Software\Classes\$x"){ "$h $x" } }; foreach($e in $exts){ if((Get-Item "$h\Software\Classes\$e\OpenWithProgids" -EA SilentlyContinue).Property -contains 'HyperWhisper.AudioFile'){ "$h $e value" } } }; Check "$n uninstall removes the app key, the ProgID and our three values" (-not $k) "left: $($k -join ', ')" }
function OpenWith($label,$file,$words,$kind,$cold){
  if($cold){ Quit } elseif(-not (Get-Process HyperWhisper -EA SilentlyContinue)){ [void](StartApp); Start-Sleep 8 }
  $pid0=@(Get-Process HyperWhisper -EA SilentlyContinue | % Id) -join ','; Check "$label app state before" ($cold -eq (-not $pid0)) "running pid='$pid0'"
  $b=Rows; $l0=(LogTxt).Length; $names=OpenMenu $file $kind; Shot "$label-menu"; DumpMenus "$label"
  if($kind -eq 'dialog'){ # the full app list behind "Choose another app"; Just once, never Always
    $ch=MenuItem '^Choose another app$'; if($ch){ ClickEl $ch }; $dl=$null; $td=Get-Date; Start-Sleep 1; Shot "$label-dialog-1s"; for($i=0;$i -lt 12 -and -not $dl;$i++){ Start-Sleep -Milliseconds 500; foreach($z in (WinList | ? { $_.C -notmatch 'CabinetWClass|Shell_|Progman|DummyDWM|EdgeUi|Console|CASCADIA' -and $_.T -notmatch '^HyperWhisper' })){ if(Find $z.H '^Just once$'){ $dl=$z; break } } }
    Rec 'INFO' "$label app list window" "class=$($dl.C) title=$($dl.T) process=$((Get-Process -Id $dl.P -EA SilentlyContinue).ProcessName) started: $((Events $td.AddSeconds(-1) | % { "$([IO.Path]::GetFileName($_.Exe)) $($_.Cmd)" }) -join ' && ')"
    if(!$dl){ Rec 'INFO' "$label no app list" ((WinList | % { "$($_.T)[$($_.C)]" }) -join '; '); Shot "$label-nodialog"; NoMenu; return }
    Start-Sleep 2; Shot "$label-dialog"; Dump $dl.H "$label-dialog"; $hw=$null; for($i=0;$i -lt 12;$i++){ $hw=Find $dl.H '^HyperWhisper' 'ListItem|Button|Text'; if($hw){ break }; $dr=[Windows.Automation.AutomationElement]::FromHandle($dl.H).Current.BoundingRectangle; [void][N]::SetCursorPos([int]($dr.X+$dr.Width/2),[int]($dr.Y+$dr.Height/2)); [N]::mouse_event(0x800,0,0,4294967176,0); Start-Sleep -Milliseconds 700 }
    Check "$label app list offers HyperWhisper" ([bool]$hw); if(!$hw){ Shot "$label-dialog-end"; NoMenu; return }
    ClickEl $hw; Start-Sleep 1; Shot "$label-dialog-picked"; $hw=Find $dl.H '^Just once$' 'Button'; if(!$hw){ Rec 'FAIL' "$label Just once" 'button not found'; NoMenu; return }
  } else {
  $hw=MenuItem '^HyperWhisper$'; Check "$label menu lists HyperWhisper" ([bool]$hw) "menu=$script:menu list=[$($names -join '; ')]"
  if(!$hw){ NoMenu; return }
  [void][N]::SetCursorPos([int]($hw.Current.BoundingRectangle.X+30),[int]($hw.Current.BoundingRectangle.Y+10)); Start-Sleep -Milliseconds 500; Shot "$label-hover" }
  $t0=Get-Date; ClickEl $hw; Start-Sleep 2; Shot "$label-after-2s"
  $row=$null; for($i=0;$i -lt 100;$i++){ $row=(Sql 'select * from Transcripts order by Date desc limit 1')[0]; if((Rows) -gt $b -and ($row.FailedReason -or ($row.Text -and $row.Text -notmatch '^Processing'))){ break }; Start-Sleep 1 }
  $secs=[int]((Get-Date)-$t0).TotalSeconds; Start-Sleep 2; Shot "$label-after"
  $ev=Events $t0.AddSeconds(-1) | ? { $_.Exe -match '\\HyperWhisper\.exe$' }; $full="$CLIPS\$file"
  $d=($ev | % { "pid=$($_.Id) parent=$([IO.Path]::GetFileName($_.Parent)) cmd=$($_.Cmd)" }) -join ' && '
  Check "$label Explorer started the app with this path" ([bool]($ev | ? { $_.Cmd -like "*`"$full`"*" -and $_.Parent -match 'explorer\.exe$' })) $d
  $pid1=@(Get-Process HyperWhisper -EA SilentlyContinue | % Id) -join ','
  if($cold){ Check "$label app is now running" ([bool]$pid1) "pid=$pid1" } else { Check "$label handed to the running app" ($pid1 -eq $pid0) "pid before=$pid0 after=$pid1" }
  $tx=LogTxt; if($tx.Length -gt $l0){ $tx=$tx.Substring($l0) }; $lg=($tx -split "`r?`n" | ? { $_ -match 'OpenedFile|TranscribeFileAsync|SingleInstance' }) ; Set-Content "$OUT\applog-$label.txt" $lg
  Rec 'INFO' "$label app log" (($lg | Select -First 6) -join ' / ')
  $n=(Rows)-$b; $ok=($n -eq 1); foreach($w in $words){ if($row.Text -notmatch $w){ $ok=$false } }
  Check "$label transcript in History" $ok "new rows=$n after ${secs}s text='$($row.Text)' model=$($row.TranscriptionModelName) fail='$($row.FailedReason)' source=$($row.AudioFilePath)"
}
function MinimalClips{
  Add-Type -AssemblyName System.Speech; $sp=New-Object Speech.Synthesis.SpeechSynthesizer
  $sp.SetOutputToWaveFile("$BASE\speech.wav"); $sp.Speak('The quick brown fox jumps over the lazy dog.')
  $sp.SetOutputToWaveFile("$CLIPS\Team meeting note.wav"); $sp.Speak('The team will meet at the library on Tuesday morning.')
  $sp.SetOutputToWaveFile("$BASE\b.wav"); $sp.Speak('Please buy seven oranges and a loaf of brown bread.')
  $sp.SetOutputToWaveFile("$BASE\c.wav"); $sp.Speak('The river was frozen and the children walked across the bridge.'); $sp.Dispose()
  Add-Type -AssemblyName System.Runtime.WindowsRuntime
  [void][Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime]; [void][Windows.Media.Transcoding.MediaTranscoder,Windows.Media.Transcoding,ContentType=WindowsRuntime]; [void][Windows.Media.MediaProperties.MediaEncodingProfile,Windows.Media.MediaProperties,ContentType=WindowsRuntime]
  $ms=[System.WindowsRuntimeSystemExtensions].GetMethods() | ? { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 }
  $op=$ms | ? { $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select -First 1; $ap=$ms | ? { $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncActionWithProgress`1' } | Select -First 1
  function Aw($o,$t){ $k=$op.MakeGenericMethod($t).Invoke($null,@($o)); [void]$k.Wait(60000); $k.Result }
  foreach($p in @(@('b.wav','Shopping list.mp3'),@('c.wav','River walk story.m4a'))){ try{
    $src=Aw ([Windows.Storage.StorageFile]::GetFileFromPathAsync("$BASE\$($p[0])")) ([Windows.Storage.StorageFile]); $dir=Aw ([Windows.Storage.StorageFolder,Windows.Storage,ContentType=WindowsRuntime]::GetFolderFromPathAsync($CLIPS)) ([Windows.Storage.StorageFolder])
    $dst=Aw ($dir.CreateFileAsync($p[1],[Windows.Storage.CreationCollisionOption,Windows.Storage,ContentType=WindowsRuntime]::ReplaceExisting)) ([Windows.Storage.StorageFile])
    $q=[Windows.Media.MediaProperties.AudioEncodingQuality,Windows.Media.MediaProperties,ContentType=WindowsRuntime]::Medium; $pr=if($p[1] -match 'mp3$'){ [Windows.Media.MediaProperties.MediaEncodingProfile]::CreateMp3($q) }else{ [Windows.Media.MediaProperties.MediaEncodingProfile]::CreateM4a($q) }
    $pre=Aw ((New-Object Windows.Media.Transcoding.MediaTranscoder).PrepareFileTranscodeAsync($src,$dst,$pr)) ([Windows.Media.Transcoding.PrepareTranscodeResult,Windows.Media.Transcoding,ContentType=WindowsRuntime])
    if(-not $pre.CanTranscode){ throw "cannot transcode: $($pre.FailureReason)" }; $k=$ap.MakeGenericMethod([double]).Invoke($null,@($pre.TranscodeAsync())); [void]$k.Wait(60000) }catch{ Rec 'INFO' "encode $($p[1])" "$_" } }
  foreach($f in Get-ChildItem $CLIPS){ $h=[IO.File]::ReadAllBytes($f.FullName)[0..11]; Rec 'INFO' 'clip' "$($f.Name) bytes=$($f.Length) header=$(($h | % { $_.ToString('x2') }) -join ' ')" } }

# ---- machine
$os=Get-CimInstance Win32_OperatingSystem; Rec 'INFO' 'machine' "$($os.Caption) $($os.Version) $env:PROCESSOR_ARCHITECTURE screen=$([Windows.Forms.Screen]::PrimaryScreen.Bounds) app=$env:APPSHA"
$CLIPS='C:\Clips for test'; New-Item -ItemType Directory -Force $CLIPS | Out-Null
& reg.exe add 'HKLM\Software\Microsoft\Windows\CurrentVersion\Policies\System\Audit' /v ProcessCreationIncludeCmdLine_Enabled /t REG_DWORD /d 1 /f | Out-Null; & auditpol.exe /set '/subcategory:{0CCE922B-69AE-11D9-BED3-505054503030}' /success:enable | Out-Null
function Tidy{ 1..6 | % { $z=Get-Process WWAHost,UserOOBEBroker -EA SilentlyContinue; if($z){ $sc=[Windows.Forms.Screen]::PrimaryScreen.Bounds; ClickXY ($sc.Width*0.84) ($sc.Height*0.86); Start-Sleep 2 } } }
if($arch -eq 'arm64'){ Get-Process wsl,wslhost,WindowsTerminal -EA SilentlyContinue | Stop-Process -Force -EA SilentlyContinue; Tidy; $script:jb=Start-Job { while($true){ Get-Process wsl,WindowsTerminal -EA SilentlyContinue | Stop-Process -Force -EA SilentlyContinue; Start-Sleep -Milliseconds 700 } } }
MinimalClips
function Baseline($tag){ foreach($f in 'Team meeting note.wav','Shopping list.mp3','River walk story.m4a'){ $e=[IO.Path]::GetExtension($f).Trim('.'); $n=OpenMenu $f 'modern'; Shot "$tag-$e-menu"; Rec 'INFO' "$tag $e Open with list" "menu=$script:menu [$($n -join '; ')]"; if($tag -match 'uninstall'){ Check "$tag $e entry is gone from the menu" ($n -and $n -notcontains 'HyperWhisper') ($n -join '; ') }; DumpMenus "$tag-$e"; NoMenu; Start-Sleep 1 } }
function Control($n){ # the same menu, somebody else's app
  $f='Team meeting note.wav'; $names=OpenMenu $f 'modern'; $pick=$names | ? { $_ -and $_ -notmatch 'HyperWhisper|Choose|Search|Store|Open with' } | Select -First 1
  if(!$pick){ Rec 'INFO' "$n control" "no other app listed: $($names -join '; ')"; NoMenu; return }
  $w0=@(WinList | % { "$($_.H)" }); $t0=Get-Date; $e=MenuItem ('^'+[regex]::Escape($pick)+'$'); ClickEl $e; Start-Sleep 12; Shot "$n-control"
  $nw=(WinList | ? { $w0 -notcontains "$($_.H)" -and $_.T } | % { "$($_.T) [$((Get-Process -Id $_.P -EA SilentlyContinue).ProcessName)]" }) -join '; '; $ev=(Events $t0 | ? { $_.Exe -notmatch 'conhost|svchost|auditpol|python|reg\.exe|git' } | % { "$([IO.Path]::GetFileName($_.Exe)) <- $([IO.Path]::GetFileName($_.Parent)) $($_.Cmd)" }) -join ' && '
  Rec 'INFO' "$n control: picked '$pick'" "new windows: $nw; processes: $ev"; Get-Process Microsoft.Media.Player,wmplayer,Clipchamp,setup_wm -EA SilentlyContinue | Stop-Process -Force -EA SilentlyContinue }
$d0=Defaults 'before-install'; [void](RegDump 'before-install'); Shot 'start'
Baseline 'before install'
foreach($x in $TYPES){ Dbl "0 settle $($x[0])" $x[1] 'Always' 'info' }; foreach($x in $TYPES){ Dbl "0 before install $($x[0])" $x[1] }; $d0=Defaults 'settled'; $k0=ExtKeys
if($env:MODE -eq 'probe'){ $n=OpenMenu 'Shopping list.mp3' 'classic'; Shot 'classic'; Rec 'INFO' 'menu windows' ((WinList | ? C -match '32768|Popup' | % { "$($_.C) pid=$($_.P) $((Get-Process -Id $_.P).ProcessName) els=$(@(Els $_.H).Count)" }) -join '; '); Rec 'INFO' 'classic list' "menu=$script:menu [$($n -join '; ')]"; DumpMenus 'classic'; NoMenu; Control 'probe'; $d=Defaults 'after-probe'; Rec 'INFO' 'done'; exit 0 }

# ---- keep the test install away from live services, give it a microphone for first-run setup
[Environment]::SetEnvironmentVariable('SENTRY_DSN','http://none@127.0.0.1:9/1','User'); $env:SENTRY_DSN='http://none@127.0.0.1:9/1'
$hl=('hyperwhisper.com','www.hyperwhisper.com','builds.hyperwhisper.com','transcribe-prod-v2.hyperwhisper.com','transcribe-staging-v2.hyperwhisper.com','transcribe-dev-v2.hyperwhisper.com' | % { "0.0.0.0 $_" }) -join "`r`n"
for($i=0;$i -lt 20;$i++){ try{ [IO.File]::AppendAllText("$env:windir\System32\drivers\etc\hosts","`r`n$hl`r`n"); break }catch{ Start-Sleep 1 } }; ipconfig /flushdns | Out-Null
$k='HKCU:\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone'; foreach($x in $k,"$k\NonPackaged",($k -replace '^HKCU','HKLM')){ New-Item $x -Force -EA SilentlyContinue | Out-Null; Set-ItemProperty $x Value 'Allow' }
# virtual audio cable
try{ Set-Service Audiosrv -StartupType Automatic; Start-Service AudioEndpointBuilder,Audiosrv }catch{ Rec 'INFO' 'audio service' "$_" }
Invoke-WebRequest https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip -OutFile "$BASE\vb.zip" -UseBasicParsing; Expand-Archive "$BASE\vb.zip" "$BASE\vb" -Force
foreach($c in Get-ChildItem "$BASE\vb\*.cat"){ $s=(Get-AuthenticodeSignature $c.FullName).SignerCertificate; if($s){ $st=New-Object Security.Cryptography.X509Certificates.X509Store 'TrustedPublisher','LocalMachine'; $st.Open('ReadWrite'); $st.Add($s); $st.Close() } }
$se=if($arch -eq 'arm64'){ Get-ChildItem "$BASE\vb\*Setup*arm*.exe" | Select -First 1 }; if(!$se){ $se=Get-Item "$BASE\vb\VBCABLE_Setup_x64.exe" }
$p=Start-Process $se.FullName -ArgumentList '-i','-h' -PassThru -WorkingDirectory "$BASE\vb"; [void]$p.WaitForExit(90000); Shot 'cable'; Start-Sleep 5; Restart-Service Audiosrv -Force -EA SilentlyContinue; Start-Sleep 5
$ep=(Get-PnpDevice -Class AudioEndpoint -EA SilentlyContinue | % { "$($_.FriendlyName)[$($_.Status)]" }) -join '; '; Check 'virtual microphone available' ($ep -match 'CABLE Output') "$($se.Name): $ep"

if($arch -eq 'arm64'){ Tidy }; Key @(0x1B)
Get-Process explorer | % { Rec 'INFO' 'explorer process' "pid=$($_.Id) started=$($_.StartTime)" }

# ---- install and first-run setup
$old="$repo\app\windows-installers\HyperWhisper-1.16.0-$arch-Setup.exe"
foreach($f in $new,$old){ Rec 'INFO' 'test installer' "$([IO.Path]::GetFileName($f)) bytes=$((Get-Item $f).Length) sha256=$((Get-FileHash $f).Hash) signature=$((Get-AuthenticodeSignature $f).Status)" }
$ex0=(Get-Process explorer | % Id) -join ','
function Vals($e){ @((Get-Item "HKCU:\Software\Classes\$e\OpenWithProgids" -EA SilentlyContinue).Property | Sort) }
# ---- the installer script of f68c1ed7 on a machine that never had the app
Install $old '1 old'; [void](RegDump 'old-installed'); [void](Onboard 'clean'); Start-Sleep 3
Listed '1 old installer' $false; foreach($x in $TYPES){ Dbl "1 old installer $($x[0])" $x[1] 'Just once' 'info' }
$da=Defaults 'after-old'; Check 'defaults unchanged by the old installer' ($d0 -eq $da)
$v0=@{}; foreach($e in $exts){ $v0[$e]=Vals $e }

# ---- the new installer over it
Quit; Install $new '2 upgrade'; Start-Sleep 5; [void](RegDump 'upgraded'); Handlers '2 upgraded'; Listed '2 upgraded' $true
Rec 'INFO' 'explorer was never restarted' "pids before=$ex0 now=$((Get-Process explorer | % Id) -join ',')"
$db1=Defaults 'after-upgrade'; Check 'defaults unchanged after upgrade' ($d0 -eq $db1)
Dbl '3 first after upgrade wav' $TYPES[0][1] 'Just once' 'info'; Dbl '3 first after upgrade mp3' $TYPES[1][1] 'esc' 'info'; Dbl '3 first after upgrade m4a' $TYPES[2][1] 'Just once' 'info'
foreach($x in $TYPES){ Dbl "3 second after upgrade $($x[0])" $x[1] 'Just once' 'info' }
foreach($x in $TYPES){ Dbl "3 third after upgrade $($x[0])" $x[1] }
$d2=Defaults 'after-double-clicks'; Check 'defaults unchanged after double-clicks' ($d0 -eq $d2)

# ---- the submenu, with only the keys the installer wrote
OpenWith '4 running wav' $TYPES[0][1] $TYPES[0][2] 'modern' $false
OpenWith '4 cold mp3' $TYPES[1][1] $TYPES[1][2] 'modern' $true
OpenWith '4 running m4a' $TYPES[2][1] $TYPES[2][2] 'modern' $false
$m=WaitWin HyperWhisper '^HyperWhisper$' 10; if($m){ [void][N]::ShowWindow($m.H,9); Start-Sleep 1; [void](Click $m.H '^History$' 5 'RadioButton'); Start-Sleep 3; Shot 'history-page' }
foreach($x in $TYPES){ Dbl "5 after use $($x[0])" $x[1] }
$d2=Defaults 'after-use'; Check 'defaults unchanged after use' ($d0 -eq $d2)
SaveLogs 'app'; Quit

# ---- uninstall, with another app's value beside ours for wav and mp3 (made up, added only now)
$cls='HKCU:\Software\Classes'; foreach($e in '.wav','.mp3'){ New-ItemProperty "$cls\$e\OpenWithProgids" 'Contoso.TestAudio' -Value '' -Force | Out-Null }
$v1=@{}; foreach($e in $exts){ $v1[$e]=(Vals $e | ? { $_ -ne 'HyperWhisper.AudioFile' }) -join ',' }
[void](RegDump 'before-uninstall'); Uninst '6'; [void](RegDump 'after-uninstall'); Gone '6'
foreach($e in $exts){ $n=(Vals $e) -join ','; Check "6 uninstall leaves the other values for $e alone" ($n -eq $v1[$e]) "others before=[$($v1[$e])] all after=[$n] key exists=$(Test-Path "$cls\$e\OpenWithProgids")" }
$d3=Defaults 'after-uninstall'; Check 'defaults unchanged after uninstall' ($d0 -eq $d3); Baseline '6 after uninstall'
foreach($x in $TYPES){ Dbl "6 after uninstall $($x[0])" $x[1] }
Get-WinEvent -FilterHashtable @{LogName='Application';ProviderName='Application Error','.NET Runtime'} -EA SilentlyContinue | ? Message -match 'HyperWhisper' | % { Rec 'INFO' 'crash event' ($_.Message.Substring(0,[Math]::Min(400,$_.Message.Length)) -replace "`r?`n",' / ') }
Rec 'INFO' 'done'
if($script:jb){ Stop-Job $script:jb }
exit 0
