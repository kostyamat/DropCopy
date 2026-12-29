# Renders the three DropCopy screens off-screen into PNGs, to check the design without clicking through it.
# powershell -STA -File tools\render-ui.ps1 -OutDir <folder> [-Sample <folder to list as a source>] [-Theme dark|light]
param([Parameter(Mandatory)][string]$OutDir, [string]$Sample = "$PSScriptRoot\..\src", [string]$Lang = "uk")
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
$exe = Join-Path $PSScriptRoot '..\src\DropCopy\bin\Release\net48\DropCopy.exe'
$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path $exe))
New-Item -ItemType Directory $OutDir -Force | Out-Null
$log = Join-Path $OutDir 'render.log'
"start" | Out-File $log

# a WPF context on this thread, so the window's async code comes back here
[Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new())
$app = [Activator]::CreateInstance($asm.GetType('DropCopy.App'))
$app.InitializeComponent()
$app.ShutdownMode = 'OnExplicitShutdown'   # closing the extra window below must not end the application
$np = [Reflection.BindingFlags]'NonPublic,Instance'
$app.GetType().GetMethod('ApplyTheme', $np).Invoke($app, $null)
$app.InitLanguage($Lang)

function Pump([int]$ms) {
    $until = [DateTime]::Now.AddMilliseconds($ms)
    while ([DateTime]::Now -lt $until) {
        $frame = [Windows.Threading.DispatcherFrame]::new()
        [Windows.Threading.Dispatcher]::CurrentDispatcher.BeginInvoke([Windows.Threading.DispatcherPriority]::Background, [Action] { $frame.Continue = $false }) | Out-Null
        [Windows.Threading.Dispatcher]::PushFrame($frame)
        Start-Sleep -Milliseconds 30
    }
}

$script:viewHost = $null
function Save-View($w, $name, [int]$height) {
    # a window that was never shown lays out nothing: render its content in a plain host instead
    if (-not $script:viewHost) {
        $content = $w.Content; $w.Content = $null
        $script:viewHost = [Windows.Controls.Border]::new()
        $script:viewHost.Background = $w.Background
        $script:viewHost.Child = $content
        [Windows.Documents.TextElement]::SetFontFamily($script:viewHost, $w.FontFamily)
        [Windows.Documents.TextElement]::SetFontSize($script:viewHost, $w.FontSize)
        [Windows.Documents.TextElement]::SetForeground($script:viewHost, $w.Foreground)
        [Windows.Media.TextOptions]::SetTextFormattingMode($script:viewHost, 'Display')
    }
    $h = $script:viewHost
    $h.Width = $w.Width; $h.Height = $height
    $h.Measure([Windows.Size]::new($w.Width, $height))
    $h.Arrange([Windows.Rect]::new(0, 0, $w.Width, $height))
    $h.UpdateLayout(); Pump 300
    $rtb = [Windows.Media.Imaging.RenderTargetBitmap]::new([int]$w.Width, $height, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $rtb.Render($h)
    $enc = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($rtb))
    $fs = [IO.File]::Create((Join-Path $OutDir "$name.png")); $enc.Save($fs); $fs.Close()
    "saved $name.png" | Out-File -Append $log
}

try {
    $w = [Activator]::CreateInstance($asm.GetType('DropCopy.MainWindow'), @(, [string[]]@()))
    $w.Width = 880
    $w.GetType().GetMethod('AddSources', $np).Invoke($w, @(, [string[]]@((Resolve-Path $Sample).Path, (Resolve-Path (Join-Path $PSScriptRoot '..\README.md')).Path)))
    Save-View $w 'warmup' 200   # detaches the content first: radio groups reset when it moves
    # pumping the dispatcher let WPF run App.OnStartup: it opened its own window in the Windows language
    foreach ($x in @($app.Windows)) { if ($x -ne $w) { $x.Close() } }
    $app.InitLanguage($Lang)
    $w.FindName('DestBox').Text = 'C:\Temp\Фото з карти'
    $w.FindName('RescueRadio').IsChecked = $true
    $w.FindName('MoveRadio').IsChecked = $true
    $w.FindName('AdvancedExpander').IsExpanded = $true
    Pump 1500
    Save-View $w "setup-$Lang" 1500
    # what a user sees first: defaults, the window at its own size
    $w.FindName('SkipRadio').IsChecked = $true; $w.FindName('CopyRadio').IsChecked = $true
    $w.FindName('AdvancedExpander').IsExpanded = $false
    Pump 800
    Save-View $w "first-$Lang" 790
    # the header button opens the robocopy settings and scrolls to them
    $btn = $w.FindName('SettingsBtn')
    $btn.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Primitives.ButtonBase]::ClickEvent, $btn))
    Pump 800
    Save-View $w "settings-$Lang" 790
    # RAW photos asked for: the card opens with its choices
    $w.FindName('AdvancedExpander').IsExpanded = $false
    $w.FindName('ConvertCheck').IsChecked = $true
    $w.FindName('SetupView').ScrollToTop()
    Pump 1500
    Save-View $w "raw-$Lang" 1450
    $w.FindName('ConvertRadio').IsChecked = $true
    Pump 500
    Save-View $w "rawonly-$Lang" 1450
    $w.FindName('ConvertCheck').IsChecked = $false; $w.FindName('CopyRadio').IsChecked = $true
    $w.FindName('SetupView').ScrollToTop()
    $w.FindName('RescueRadio').IsChecked = $true; $w.FindName('MoveRadio').IsChecked = $true
    $w.FindName('AdvancedExpander').IsExpanded = $true
    Pump 500
    "move=$($w.FindName('MoveRadio').IsChecked) copy=$($w.FindName('CopyRadio').IsChecked) rescue=$($w.FindName('RescueRadio').IsChecked)" | Out-File -Append $log

    # ---- run screen with a made-up state
    $core = 'DropCopy.Core.'
    $loc = $asm.GetType($core + 'Loc')
    $p = [Activator]::CreateInstance($asm.GetType($core + 'ProgressState'))
    $p.Phase = [Enum]::Parse($asm.GetType($core + 'Phase'), 'Copy')
    $p.PhaseText = $loc::T('Job.MovingCopying')
    $p.TotalBytes = 395GB; $p.DoneBytes = 212.4GB; $p.TotalFiles = 26905; $p.DoneFiles = 11623; $p.AlreadyThere = 1204; $p.BadFiles = 3
    $p.CurrentFile = 'E:\DCIM\100CANON\MVI_4471.MP4'
    $p.Detail = $loc::F('Det.Attempt', $loc::T('Err.23'), 2, 4); $p.DetailIsWarning = $true
    $p.AddEvent($loc::F('Ev.ToCopy', 25701, '395 GB'))
    $p.AddEvent($loc::F('Ev.ErrorAt', $loc::T('Err.23'), 'E:\DCIM\100CANON\MVI_4410.MP4'))
    $p.AddEvent($loc::F('Ev.ErrorAt', $loc::T('Err.23'), 'E:\DCIM\100CANON\IMG_4398.JPG'))
    $f = $w.GetType()
    $f.GetField('_progress', $np).SetValue($w, $p)
    $opts = [Activator]::CreateInstance($asm.GetType($core + 'JobOptions'))
    $opts.Mode = [Enum]::Parse($asm.GetType($core + 'CopyMode'), 'Move'); $opts.BadMode = [Enum]::Parse($asm.GetType($core + 'BadFileMode'), 'Rescue'); $opts.VerifyHash = $true
    $f.GetMethod('PlanPhases', $np).Invoke($w, @($opts))
    $f.GetMethod('ShowView', $np).Invoke($w, @($w.FindName('RunView')))
    $speed = $f.GetField('_speed', $np).GetValue($w)
    $speed.GetType().GetMethod('Add').Invoke($speed, @([long](200GB)))
    Start-Sleep -Milliseconds 1100
    $f.GetMethod('RenderProgress', $np).Invoke($w, $null)
    Save-View $w "run-$Lang" 820

    # ---- report screen with a made-up result
    $r = [Activator]::CreateInstance($asm.GetType($core + 'JobReport'))
    $r.Started = [DateTime]::Now.AddMinutes(-38); $r.Finished = [DateTime]::Now; $r.Mode = $opts.Mode; $r.Destination = 'D:\Фото з карти'
    $st = $asm.GetType($core + 'FileStatus')
    $mk = {
        param($status, $path, $size, $code, $unread, $note)
        $e = [Activator]::CreateInstance($asm.GetType($core + 'FileEntry'))
        $e.Status = [Enum]::Parse($st, $status); $e.Source = $path; $e.Target = $path -replace '^E:', 'D:\Фото з карти'; $e.Size = $size
        $e.ErrorCode = $code; $e.UnreadableBytes = $unread; $e.Note = $note; $e.SourceDeleted = $status -eq 'Copied'
        $r.Files.Add($e)
    }
    1..40 | ForEach-Object { & $mk 'Copied' "E:\DCIM\IMG_$_.JPG" 6MB 0 0 $null }
    & $mk 'AlreadyThere' 'E:\DCIM\IMG_1.JPG' 6MB 0 0 $null
    & $mk 'Rescued' 'E:\DCIM\100CANON\MVI_4410.MP4' 1.8GB 23 64KB $null
    $r.Files[$r.Files.Count - 1].RepairedCopy = 'D:\Фото з карти\DCIM\100CANON\MVI_4410.repaired.MP4'
    & $mk 'Failed' 'E:\DCIM\100CANON\IMG_4398.JPG' 5MB 23 0 $null
    & $mk 'Recovered' 'E:\DCIM\100CANON\IMG_4399.JPG' 5MB 23 0 $null
    $f.GetField('_report', $np).SetValue($w, $r)
    $f.GetField('_jobOptions', $np).SetValue($w, $opts)
    $w.TaskbarItemInfo = [Windows.Shell.TaskbarItemInfo]::new()
    $f.GetMethod('ShowReport', $np).Invoke($w, $null)
    Save-View $w "report-$Lang" 820
    # ShowReport keeps a copy of every report in %APPDATA%\DropCopy\reports: drop the one for this made-up job
    $auto = Join-Path $env:APPDATA ("DropCopy\reports\DropCopy-{0:yyyyMMdd-HHmmss}.txt" -f $r.Started)
    if (Test-Path $auto) { Remove-Item $auto }
}
catch { $_.Exception.ToString() | Out-File -Append $log; $_.InvocationInfo.PositionMessage | Out-File -Append $log }
"end" | Out-File -Append $log
