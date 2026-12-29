using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DropCopy.Core;
using DropCopy.UI;

namespace DropCopy
{
    public partial class MainWindow : Window
    {
        private readonly Settings _settings = Settings.Load();
        private readonly ObservableCollection<SourceVM> _sources = new ObservableCollection<SourceVM>();
        private readonly bool _startedWithArgs;
        private CancellationTokenSource _measureCts = new CancellationTokenSource();

        // running job
        private ProgressState _progress;
        private CancellationTokenSource _jobCts;
        private volatile bool _paused;
        private DispatcherTimer _timer;
        private readonly SpeedMeter _speed = new SpeedMeter();
        private Phase _lastPhase;
        private int _eventsSeen = -1;
        private JobReport _report;
        private JobOptions _jobOptions;
        private readonly List<Phase> _plannedPhases = new List<Phase>();

        // update offer
        private Func<Task> _updateAction;
        private CancellationTokenSource _updateCts;

        public MainWindow(string[] args)
        {
            InitializeComponent();
            SourcesList.ItemsSource = _sources;
            _sources.CollectionChanged += (s, e) => RefreshSummary();

            WireEvents();
            LoadOptions(_settings.Options);
            RefreshDestChips();
            RefreshFfmpegStatus();

            var paths = args.Where(a => File.Exists(a) || Directory.Exists(a)).ToList();
            _startedWithArgs = paths.Count > 0;
            AddSources(paths);
            if (_settings.RecentDestinations.Count > 0 && !_startedWithArgs) DestBox.Text = _settings.RecentDestinations[0];

            SourceInitialized += (s, e) =>
            {
                var bg = (Color)Application.Current.Resources["BgColor"];
                Native.StyleTitleBar(new WindowInteropHelper(this).Handle, App.Dark, bg.R | (bg.G << 8) | (bg.B << 16));
            };
            Loaded += async (s, e) =>
            {
                // dropped onto the program or its shortcut: ask where at once
                if (_startedWithArgs) await Dispatcher.InvokeAsync(PickDestination, DispatcherPriority.ApplicationIdle);
                await AutoCheckUpdatesAsync();
            };
            Closing += OnClosing;

            UpdatePauseButton();
            LangBtn.Click += (s, e) => { LangList.ItemsSource = Loc.Names(); LangPopup.IsOpen = true; };
            Action onLang = () => Dispatcher.Invoke(RefreshTexts);
            Loc.Changed += onLang;
            Closed += (s, e) => Loc.Changed -= onLang;
        }

        // =====================================================================  wiring

        private void WireEvents()
        {
            DragEnter += OnDragOver; DragOver += OnDragOver;
            DragLeave += (s, e) => DropVeil.Visibility = Visibility.Collapsed;
            Drop += OnDrop;

            AddFolderBtn.Click += (s, e) =>
            {
                string p = FolderPicker.Pick(Handle, Loc.T("Src.PickFolderTitle"), null);
                if (p != null) AddSources(new[] { p });
            };
            AddFilesBtn.Click += (s, e) =>
            {
                var d = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = Loc.T("Src.PickFilesTitle") };
                if (d.ShowDialog(this) == true) AddSources(d.FileNames);
            };
            BrowseBtn.Click += (s, e) => PickDestination();
            DestBox.TextChanged += (s, e) => { RefreshDestInfo(); RefreshCommandPreview(); };

            CopyRadio.Checked += (s, e) => ModeChanged();
            MoveRadio.Checked += (s, e) => ModeChanged();
            ConvertRadio.Checked += (s, e) => ModeChanged();
            ConvertCheck.Checked += (s, e) => ConvertChanged();
            ConvertCheck.Unchecked += (s, e) => ConvertChanged();
            foreach (var rb in new[] { FastRadio, CameraRadio, BestRadio, JpegRadio, TiffRadio, PngRadio }) rb.Checked += (s, e) => ConvertChanged();
            QualityMinus.Click += (s, e) => { QualityText.Text = Math.Max(50, Num(QualityText) - 2).ToString(); };
            QualityPlus.Click += (s, e) => { QualityText.Text = Math.Min(100, Num(QualityText) + 2).ToString(); };
            SizeMinus.Click += (s, e) => { _sizeIndex = Math.Min(SizePresets.Length - 1, _sizeIndex + 1); ConvertChanged(); };
            SizePlus.Click += (s, e) => { _sizeIndex = Math.Max(0, _sizeIndex - 1); ConvertChanged(); };
            RefreshRawStatus();
            SkipRadio.Checked += (s, e) => BadModeChanged();
            RetryRadio.Checked += (s, e) => BadModeChanged();
            RescueRadio.Checked += (s, e) => BadModeChanged();

            RetriesMinus.Click += (s, e) => Step(RetriesText, -1, 0, 20);
            RetriesPlus.Click += (s, e) => Step(RetriesText, +1, 0, 20);
            ThreadsMinus.Click += (s, e) => Step(ThreadsText, -1, 1, 64);
            ThreadsPlus.Click += (s, e) => Step(ThreadsText, +1, 1, 64);
            WaitMinus.Click += (s, e) => Step(WaitText, -1, 0, 60);
            WaitPlus.Click += (s, e) => Step(WaitText, +1, 0, 60);
            StallMinus.Click += (s, e) => Step(StallText, -15, 15, 600);
            StallPlus.Click += (s, e) => Step(StallText, +15, 15, 600);
            foreach (var cb in new[] { AttrCheck, JunctionCheck, UnbufferedCheck, EmptyDirsCheck, HashCheck, RepairMediaCheck })
            {
                cb.Checked += (s, e) => RefreshCommandPreview();
                cb.Unchecked += (s, e) => RefreshCommandPreview();
            }
            foreach (var tb in new[] { ExcludeFilesBox, ExcludeDirsBox, ExtraArgsBox })
                tb.TextChanged += (s, e) => RefreshCommandPreview();

            StartBtn.Click += (s, e) => StartJob(null);
            PauseBtn.Click += (s, e) => TogglePause();
            CancelBtn.Click += (s, e) => CancelJob();
            NewJobBtn.Click += (s, e) => { _sources.Clear(); ShowView(SetupView); };
            SaveReportBtn.Click += (s, e) => SaveReport();
            OpenDestBtn.Click += (s, e) => OpenFolder(_report?.Mode == CopyMode.Convert ? _report.ConvertRoots.FirstOrDefault(Directory.Exists) ?? _report.Destination : _report?.Destination);
            RetryBtn.Click += (s, e) => RetryProblems();

            CheckUpdatesBtn.Click += async (s, e) => await CheckUpdatesAsync(manual: true);
            // the robocopy settings sit at the bottom of a long page: one click opens them and scrolls there
            SettingsBtn.Click += (s, e) =>
            {
                AdvancedExpander.IsExpanded = true;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    var top = AdvancedExpander.TransformToAncestor(SetupView).Transform(new Point(0, 0)).Y;
                    SetupView.ScrollToVerticalOffset(SetupView.VerticalOffset + top - 8);
                }), DispatcherPriority.Loaded);
            };
            UpdateLaterBtn.Click += (s, e) => DismissUpdate();
            UpdateNowBtn.Click += async (s, e) => { if (_updateAction != null) await _updateAction(); };
        }

        private IntPtr Handle => new WindowInteropHelper(this).Handle;

        private void Step(TextBlock t, int delta, int min, int max)
        {
            int.TryParse(t.Text, out int v);
            t.Text = Math.Max(min, Math.Min(max, v + delta)).ToString();
            RefreshCommandPreview();
        }

        private static int Num(TextBlock t) => int.TryParse(t.Text, out int v) ? v : 0;

        // =====================================================================  options

        private void LoadOptions(JobOptions o)
        {
            CopyRadio.IsChecked = o.Mode == CopyMode.Copy;
            MoveRadio.IsChecked = o.Mode == CopyMode.Move;
            ConvertRadio.IsChecked = o.Mode == CopyMode.Convert;
            ConvertCheck.IsChecked = o.ConvertRaw;
            FastRadio.IsChecked = o.ConvertMethod == Core.Raw.ConvertMethod.Fast;
            CameraRadio.IsChecked = o.ConvertMethod == Core.Raw.ConvertMethod.Camera;
            BestRadio.IsChecked = o.ConvertMethod == Core.Raw.ConvertMethod.Best;
            JpegRadio.IsChecked = o.ConvertFormat == Core.Raw.ConvertFormat.Jpeg;
            TiffRadio.IsChecked = o.ConvertFormat == Core.Raw.ConvertFormat.Tiff16;
            PngRadio.IsChecked = o.ConvertFormat == Core.Raw.ConvertFormat.Png;
            QualityText.Text = (o.ConvertQuality <= 0 ? 92 : o.ConvertQuality).ToString();
            _sizeIndex = Math.Max(0, Array.IndexOf(SizePresets, o.ConvertLongSide));
            SkipRadio.IsChecked = o.BadMode == BadFileMode.Skip;
            RetryRadio.IsChecked = o.BadMode == BadFileMode.Retry;
            RescueRadio.IsChecked = o.BadMode == BadFileMode.Rescue;
            RetriesText.Text = o.Retries.ToString();
            ThreadsText.Text = o.Threads.ToString();
            WaitText.Text = o.WaitSeconds.ToString();
            StallText.Text = o.StallSeconds.ToString();
            HashCheck.IsChecked = o.VerifyHash;
            RepairMediaCheck.IsChecked = o.RepairMedia;
            AttrCheck.IsChecked = o.CopyAttributes;
            JunctionCheck.IsChecked = o.SkipJunctions;
            UnbufferedCheck.IsChecked = o.Unbuffered;
            EmptyDirsCheck.IsChecked = o.RemoveEmptySourceDirs;
            ExcludeFilesBox.Text = o.ExcludeFiles;
            ExcludeDirsBox.Text = o.ExcludeDirs;
            ExtraArgsBox.Text = o.ExtraArgs;
            ModeChanged(); BadModeChanged(); ConvertChanged();
        }

        private JobOptions ReadOptions() => new JobOptions
        {
            Mode = ConvertRadio.IsChecked == true ? CopyMode.Convert : MoveRadio.IsChecked == true ? CopyMode.Move : CopyMode.Copy,
            ConvertRaw = ConvertCheck.IsChecked == true,
            ConvertMethod = CameraRadio.IsChecked == true ? Core.Raw.ConvertMethod.Camera : BestRadio.IsChecked == true ? Core.Raw.ConvertMethod.Best : Core.Raw.ConvertMethod.Fast,
            ConvertFormat = TiffRadio.IsChecked == true ? Core.Raw.ConvertFormat.Tiff16 : PngRadio.IsChecked == true ? Core.Raw.ConvertFormat.Png : Core.Raw.ConvertFormat.Jpeg,
            ConvertQuality = Math.Max(50, Math.Min(100, Num(QualityText))),
            ConvertLongSide = SizePresets[_sizeIndex],
            BadMode = RescueRadio.IsChecked == true ? BadFileMode.Rescue : RetryRadio.IsChecked == true ? BadFileMode.Retry : BadFileMode.Skip,
            Retries = Num(RetriesText),
            Threads = Math.Max(1, Num(ThreadsText)),
            WaitSeconds = Num(WaitText),
            StallSeconds = Math.Max(15, Num(StallText)),
            VerifyHash = HashCheck.IsChecked == true,
            RepairMedia = RepairMediaCheck.IsChecked == true,
            CopyAttributes = AttrCheck.IsChecked == true,
            SkipJunctions = JunctionCheck.IsChecked == true,
            Unbuffered = UnbufferedCheck.IsChecked == true,
            RemoveEmptySourceDirs = EmptyDirsCheck.IsChecked == true,
            ExcludeFiles = ExcludeFilesBox.Text.Trim(),
            ExcludeDirs = ExcludeDirsBox.Text.Trim(),
            ExtraArgs = ExtraArgsBox.Text.Trim(),
        };

        private void ModeChanged()
        {
            bool move = MoveRadio.IsChecked == true, convert = ConvertRadio.IsChecked == true;
            MoveNote.Visibility = move ? Visibility.Visible : Visibility.Collapsed;
            BadSection.Visibility = convert ? Visibility.Collapsed : Visibility.Visible;
            StartBtn.Content = Loc.T(convert ? "Btn.Convert" : move ? "Btn.Move" : "Btn.Copy");
            ConvertChanged();
            RefreshCommandPreview();
        }

        // long side of the converted photos: 0 = as the camera made it
        private static readonly int[] SizePresets = { 0, 6000, 4000, 3000, 2048, 1600, 1080 };
        private int _sizeIndex;

        private void ConvertChanged()
        {
            if (ConvertPanel == null) return;
            bool only = ConvertRadio.IsChecked == true, on = only || ConvertCheck.IsChecked == true;
            ConvertCheck.Visibility = only ? Visibility.Collapsed : Visibility.Visible;
            ConvertOnlyNote.Visibility = only ? Visibility.Visible : Visibility.Collapsed;
            ConvertPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            bool jpeg = JpegRadio.IsChecked == true && CameraRadio.IsChecked != true;
            QualityRow.Visibility = jpeg ? Visibility.Visible : Visibility.Collapsed;
            SizeText.Text = SizePresets[_sizeIndex] == 0 ? Loc.T("Raw.SizeFull") : SizePresets[_sizeIndex] + " px";
            string fmt = TiffRadio.IsChecked == true ? "TIFF" : PngRadio.IsChecked == true ? "PNG" : "JPEG";
            ConvertWhere.Text = only ? Loc.T("Raw.WhereOnly") : Loc.F("Raw.WhereCopy", fmt);
        }

        private async void RefreshRawStatus()
        {
            string text = await Task.Run(() =>
            {
                if (!Core.Raw.LibRaw.Available) return Loc.T("Conv.NoLibRaw");
                string s = Core.Raw.GpuDevelop.Available ? Loc.F("Raw.StatusGpu", Core.Raw.GpuDevelop.DeviceName) : Loc.T("Raw.StatusCpu");
                if (Core.Raw.ExifTool.Find() == null) s += " " + Loc.T("Ev.ConvertNoExif");
                return s;
            });
            ConvertStatus.Text = text;
        }

        private void BadModeChanged()
        {
            bool retry = RetryRadio.IsChecked == true, rescue = RescueRadio.IsChecked == true;
            RetriesRow.Visibility = retry || rescue ? Visibility.Visible : Visibility.Collapsed;
            RetriesLabel.Text = Loc.T(rescue ? "Bad.RetriesRescue" : "Bad.RetriesRetry");
            RepairRow.Visibility = rescue ? Visibility.Visible : Visibility.Collapsed;
            RefreshCommandPreview();
        }

        private void RefreshFfmpegStatus()
        {
            string exe = Ffmpeg.Find();
            RepairMediaCheck.IsEnabled = exe != null;
            FfmpegStatus.Text = exe == null
                ? Loc.T("Bad.FfmpegMissing")
                : Loc.F("Bad.FfmpegReady", Ffmpeg.Version(exe) ?? "");
        }

        private void RefreshCommandPreview()
        {
            if (CommandPreview == null) return;
            var o = ReadOptions();
            string dest = string.IsNullOrWhiteSpace(DestBox.Text) ? Loc.T("Adv.CmdTo") : DestBox.Text.Trim();
            var first = _sources.FirstOrDefault();
            // plain string joins: the placeholders contain characters Path.Combine rejects
            var unit = first == null || first.Item.IsFile
                ? new CopyUnit { SourceDir = first == null ? Loc.T("Adv.CmdFrom") : Path.GetDirectoryName(first.Item.Path), TargetDir = dest, FileNames = first == null ? null : new List<string> { Path.GetFileName(first.Item.Path) } }
                : new CopyUnit { SourceDir = first.Item.Path, TargetDir = dest.TrimEnd('\\') + "\\" + first.Item.TargetName };
            int retries = o.BadMode == BadFileMode.Retry ? o.Retries : 0;
            CommandPreview.Text = "robocopy " + RobocopyRunner.BuildArguments(unit, o, retries, Loc.T("Adv.CmdLog")) +
                                  (_sources.Count > 1 ? "\n" + Loc.F("Adv.CmdMore", _sources.Count) : "");
        }

        // =====================================================================  sources

        private void OnDragOver(object sender, DragEventArgs e)
        {
            bool ok = SetupView.Visibility == Visibility.Visible && e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
            DropVeil.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
            e.Handled = true;
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            DropVeil.Visibility = Visibility.Collapsed;
            if (SetupView.Visibility != Visibility.Visible) return;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                AddSources(paths);
                Activate();
                if (string.IsNullOrWhiteSpace(DestBox.Text))
                    Dispatcher.BeginInvoke(new Action(PickDestination), DispatcherPriority.ApplicationIdle);
            }
        }

        private void AddSources(IEnumerable<string> paths)
        {
            foreach (var raw in paths)
            {
                string p = raw.TrimEnd('\\');
                if (p.EndsWith(":")) p += "\\";
                if (_sources.Any(s => string.Equals(s.Item.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
                bool isFile = File.Exists(p);
                if (!isFile && !Directory.Exists(p)) continue;
                var item = new SourceItem { Path = p, IsFile = isFile, TargetName = isFile ? Path.GetFileName(p) : Scanner.TargetNameFor(p), Scanning = true };
                var vm = new SourceVM(item);
                _sources.Add(vm);
                MeasureAsync(vm);
            }
            EmptyHint.Visibility = _sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshCommandPreview();
        }

        private async void MeasureAsync(SourceVM vm)
        {
            var ct = _measureCts.Token;
            var scanner = new Scanner(ReadOptions());
            try
            {
                await Task.Run(() => scanner.Measure(vm.Item, ct, () => Dispatcher.BeginInvoke(new Action(() => { vm.Refresh(); RefreshSummary(); }))), ct);
            }
            catch (OperationCanceledException) { return; }
            vm.Item.Scanning = false;
            vm.Refresh();
            RefreshSummary();
        }

        private void RemoveSource_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is SourceVM vm) _sources.Remove(vm);
            EmptyHint.Visibility = _sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshCommandPreview();
        }

        private void RefreshSummary()
        {
            if (_sources.Count == 0) { SummaryText.Text = Loc.T("Foot.AddSomething"); StartBtn.IsEnabled = false; return; }
            long bytes = _sources.Sum(s => s.Item.Bytes);
            int files = _sources.Sum(s => s.Item.Files);
            bool scanning = _sources.Any(s => s.Item.Scanning);
            SummaryText.Text = $"{Loc.Plural(_sources.Count, "Source")} · {Fmt.Files(files)} · {Fmt.Bytes(bytes)}" + (scanning ? " · " + Loc.T("Foot.Counting") : "");
            StartBtn.IsEnabled = !string.IsNullOrWhiteSpace(DestBox.Text);
            RefreshDestInfo();
        }

        // =====================================================================  destination

        private void PickDestination()
        {
            string start = !string.IsNullOrWhiteSpace(DestBox.Text) ? DestBox.Text : _settings.RecentDestinations.FirstOrDefault();
            bool moving = MoveRadio.IsChecked == true;
            string title = _sources.Count == 1 ? Loc.F(moving ? "Dst.PickTitleMoveOne" : "Dst.PickTitleOne", _sources[0].Item.TargetName) : Loc.T(moving ? "Dst.PickTitleMove" : "Dst.PickTitle");
            string p = FolderPicker.Pick(Handle, title, start);
            if (p != null) DestBox.Text = p;
        }

        private void DestChip_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is string p) DestBox.Text = p;
        }

        private void RefreshDestChips()
        {
            var chips = new List<DestChip>();
            foreach (var r in _settings.RecentDestinations.Where(Directory.Exists).Take(5))
                chips.Add(new DestChip { Glyph = "", Label = ShortPath(r), Path = r });
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable && d.DriveType != DriveType.Network)) continue;
                    string label = string.IsNullOrEmpty(d.VolumeLabel) ? d.Name.TrimEnd('\\') : $"{d.VolumeLabel} ({d.Name.TrimEnd('\\')})";
                    chips.Add(new DestChip
                    {
                        Glyph = d.DriveType == DriveType.Removable ? "" : d.DriveType == DriveType.Network ? "" : "",
                        Label = label, Sub = Loc.F("Dst.FreeChip", Fmt.Bytes(d.AvailableFreeSpace)), Path = d.RootDirectory.FullName,
                    });
                }
                catch { }
            }
            DestChips.ItemsSource = chips;
        }

        private static string ShortPath(string p)
        {
            if (p.Length <= 42) return p;
            return Path.GetPathRoot(p) + "…\\" + Path.GetFileName(p.TrimEnd('\\'));
        }

        private void RefreshDestInfo()
        {
            if (DestInfo == null) return;
            string dest = DestBox.Text.Trim();
            StartBtn.IsEnabled = _sources.Count > 0 && dest.Length > 0;
            if (dest.Length == 0) { DestInfo.Text = Loc.T("Dst.Choose"); DestInfo.Foreground = (Brush)FindResource("SubBrush"); return; }
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dest)));
                long need = _sources.Sum(s => s.Item.Bytes);
                string where = _sources.Count == 1 && !_sources[0].Item.IsFile ? Loc.F("Dst.WillCreate", Path.Combine(dest, _sources[0].Item.TargetName)) + " " : "";
                string fs = drive.DriveFormat;
                if (need > drive.AvailableFreeSpace)
                {
                    DestInfo.Text = where + Loc.F("Dst.NoSpace", Fmt.Bytes(need), Fmt.Bytes(drive.AvailableFreeSpace));
                    DestInfo.Foreground = (Brush)FindResource("DangerBrush");
                }
                else
                {
                    DestInfo.Text = where + Loc.F("Dst.Free", Fmt.Bytes(drive.AvailableFreeSpace), drive.Name.TrimEnd('\\'), fs, Fmt.Bytes(need)) +
                                    (fs == "FAT32" ? " " + Loc.T("Dst.Fat32") : "");
                    DestInfo.Foreground = (Brush)FindResource("SubBrush");
                }
                foreach (var s in _sources)
                {
                    string src = Path.GetFullPath(s.Item.Path).TrimEnd('\\') + "\\";
                    string dst = Path.GetFullPath(dest).TrimEnd('\\') + "\\";
                    if (!s.Item.IsFile && dst.StartsWith(src, StringComparison.OrdinalIgnoreCase))
                    {
                        DestInfo.Text = Loc.F("Dst.IntoItself", s.Item.TargetName);
                        DestInfo.Foreground = (Brush)FindResource("DangerBrush");
                        StartBtn.IsEnabled = false;
                    }
                    else if (s.Item.IsFile && string.Equals(Path.GetDirectoryName(s.Item.Path).TrimEnd('\\') + "\\", dst, StringComparison.OrdinalIgnoreCase))
                    {
                        DestInfo.Text = Loc.F("Dst.SameFolder", s.Item.TargetName);
                        DestInfo.Foreground = (Brush)FindResource("DangerBrush");
                        StartBtn.IsEnabled = false;
                    }
                }
            }
            catch
            {
                DestInfo.Text = Loc.T("Dst.NoPath");
                DestInfo.Foreground = (Brush)FindResource("WarnBrush");
            }
        }

        // =====================================================================  run

        private void ShowView(FrameworkElement view)
        {
            SetupView.Visibility = view == SetupView ? Visibility.Visible : Visibility.Collapsed;
            RunView.Visibility = view == RunView ? Visibility.Visible : Visibility.Collapsed;
            ReportView.Visibility = view == ReportView ? Visibility.Visible : Visibility.Collapsed;
            SetupFooter.Visibility = SetupView.Visibility;
            RunFooter.Visibility = RunView.Visibility;
            ReportFooter.Visibility = ReportView.Visibility;
            SettingsBtn.Visibility = SetupView.Visibility;
            if (view == SetupView) { EmptyHint.Visibility = _sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed; RefreshDestChips(); RefreshSummary(); }
        }

        private void StartJob(IList<FileEntry> retryOnly)
        {
            string dest = retryOnly != null ? _report.Destination : DestBox.Text.Trim();
            if (dest.Length == 0) { PickDestination(); return; }
            try { dest = Path.GetFullPath(dest); }
            catch { MessageBox.Show(this, Loc.T("Run.BadPath"), "DropCopy"); return; }

            var options = retryOnly != null ? _jobOptions : ReadOptions();
            if (retryOnly == null)
            {
                _settings.Options = options;
                _settings.RememberDestination(dest);
                _settings.Save();
            }
            _jobOptions = options;

            var items = retryOnly != null ? _report.Sources : _sources.Select(s => s.Item).ToList();
            _progress = new ProgressState();
            _jobCts = new CancellationTokenSource();
            _paused = false;
            _speed.Reset();
            _eventsSeen = -1;
            EventsList.ItemsSource = null;
            PlanPhases(options);
            UpdatePauseButton();
            ShowView(RunView);
            HeaderSub.Text = Loc.F(options.Mode == CopyMode.Convert ? "Run.ConvertingTo" : options.Mode == CopyMode.Move ? "Run.MovingTo" : "Run.CopyingTo", dest);

            var engine = new JobEngine(options, _progress, _jobCts.Token, () => _paused);
            _timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
            _timer.Tick += (s, e) => RenderProgress();
            _timer.Start();

            Task.Run(() => engine.Run(items, dest, retryOnly)).ContinueWith(t =>
            {
                _timer.Stop();
                RenderProgress();
                _report = t.IsFaulted ? new JobReport { FatalError = t.Exception?.InnerException?.Message, Destination = dest, Started = DateTime.Now, Finished = DateTime.Now } : t.Result;
                ShowReport();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void PlanPhases(JobOptions o)
        {
            _plannedPhases.Clear();
            if (o.Mode == CopyMode.Convert) { _plannedPhases.Add(Phase.Scan); _plannedPhases.Add(Phase.Convert); _lastPhase = Phase.Idle; return; }
            _plannedPhases.Add(Phase.Copy);   // the count runs next to the copy, not before it
            if (o.ConvertRaw) _plannedPhases.Add(Phase.Convert);
            if (o.BadMode == BadFileMode.Rescue) _plannedPhases.Add(Phase.Rescue);
            if (o.BadMode == BadFileMode.Rescue && o.RepairMedia && Ffmpeg.Find() != null) _plannedPhases.Add(Phase.Repair);
            if (o.VerifyHash) _plannedPhases.Add(Phase.Verify);
            if (o.Mode == CopyMode.Move) _plannedPhases.Add(Phase.DeleteSource);
            _plannedPhases.Sort();   // enum order is the order the engine runs them in
            _lastPhase = Phase.Idle;
        }

        private static string PhaseName(Phase p) => Loc.T("Phase." + p);

        private void RenderProgress()
        {
            var p = _progress;
            if (p == null) return;
            var phase = p.Phase;
            if (phase != _lastPhase)
            {
                _lastPhase = phase;
                _speed.Reset();
                _phaseClock.Restart();
                int cur = _plannedPhases.IndexOf(phase);
                var accent = (Brush)FindResource("AccentBrush");
                PhaseSteps.ItemsSource = _plannedPhases.Select((ph, i) => new PhaseStep
                {
                    Text = (i < cur || phase == Phase.Done ? "✓ " : "") + PhaseName(ph),
                    Back = i == cur ? accent : (Brush)FindResource("FieldBrush"),
                    Fore = i == cur ? Brushes.White : (Brush)FindResource(i < cur || phase == Phase.Done ? "TextBrush" : "SubBrush"),
                }).ToList();
            }

            PhaseTitle.Text = (_paused ? Loc.T("Run.PausedPrefix") + " · " : "") + (string.IsNullOrEmpty(p.PhaseText) ? PhaseName(phase) : p.PhaseText);
            bool counting = p.Counting;
            // until the count is done the totals still grow: show what the window measured before the start
            long total = counting ? Math.Max(p.TotalBytes, p.EstimateBytes) : p.TotalBytes;
            int totalFiles = counting ? Math.Max(p.TotalFiles, p.EstimateFiles) : p.TotalFiles;
            long done = Math.Min(p.DoneBytes, total);
            string of = counting ? "Run.OfAbout" : "Run.Of";
            if (phase == Phase.Scan)
            {
                MainProgress.IsIndeterminate = true;
                PercentText.Text = "";
                VolumeValue.Text = Fmt.Bytes(p.TotalBytes);
                FilesValue.Text = Fmt.Count(p.TotalFiles);
                SpeedValue.Text = "—"; EtaValue.Text = "—";
            }
            else
            {
                MainProgress.IsIndeterminate = false;
                double frac = total > 0 ? (double)done / total : (totalFiles > 0 ? (double)Math.Min(p.DoneFiles, totalFiles) / totalFiles : counting ? 0 : 1);
                MainProgress.Value = frac * 1000;
                PercentText.Text = ((int)(frac * 100)).ToString() + " %";
                VolumeValue.Text = Loc.F(of, Fmt.Bytes(done), Fmt.Bytes(total));
                FilesValue.Text = Loc.F(of, Fmt.Count(Math.Min(p.DoneFiles, totalFiles)), Fmt.Count(totalFiles));
                if (phase == Phase.Convert)
                {
                    // photos, not bytes: a rate in photos a second and the time left from it
                    double pps = _phaseClock.Elapsed.TotalSeconds > 1 ? p.DoneFiles / _phaseClock.Elapsed.TotalSeconds : 0;
                    VolumeValue.Text = Loc.F("Run.ConvertedOf", Fmt.Count(p.ConvertDone), Fmt.Count(p.ConvertTotal));
                    SpeedValue.Text = _paused ? Loc.T("Run.Paused") : pps > 0 ? Loc.F("Run.PhotosPerSec", pps.ToString("0.0", Loc.Culture)) : "—";
                    EtaValue.Text = pps > 0 && totalFiles > p.DoneFiles ? "~" + Fmt.Duration(TimeSpan.FromSeconds((totalFiles - p.DoneFiles) / pps)) : "—";
                }
                else
                {
                    double bps = _paused ? 0 : _speed.Add(done);
                    SpeedValue.Text = _paused ? Loc.T("Run.Paused") : Fmt.Speed(bps);
                    EtaValue.Text = bps > 0 && total > done ? "~" + Fmt.Duration(TimeSpan.FromSeconds((total - done) / bps)) : "—";
                }
            }
            TaskbarProgress(phase == Phase.Scan ? -1 : total > 0 ? (double)done / total : 0);

            string cf = p.CurrentFile ?? "";
            CurrentName.Text = cf.Length == 0 ? "—" : Path.GetFileName(cf);
            CurrentDir.Text = cf.Length == 0 ? "" : Path.GetDirectoryName(cf);
            string detail = p.Detail;
            DetailBox.Visibility = string.IsNullOrEmpty(detail) ? Visibility.Collapsed : Visibility.Visible;
            DetailText.Text = detail;
            DetailIcon.Text = p.DetailIsWarning ? "" : "";
            DetailIcon.Foreground = (Brush)FindResource(p.DetailIsWarning ? "WarnBrush" : "AccentBrush");

            var parts = new List<string>();
            if (counting) parts.Add(Loc.T("Foot.Counting"));
            if (p.AlreadyThere > 0) parts.Add(Loc.F("Run.AlreadyThere", Fmt.Files(p.AlreadyThere)));
            if (p.BadFiles > 0) parts.Add(Loc.F("Run.Problems", Fmt.Files(p.BadFiles)));
            if (p.ConvertTotal > 0 && phase != Phase.Convert) parts.Add(Loc.F("Run.ConvertedCount", Fmt.Count(p.ConvertDone), Fmt.Count(p.ConvertTotal)));
            if (p.ConvertFailed > 0) parts.Add(Loc.F("Run.ConvertFailed", Fmt.Count(p.ConvertFailed)));
            CountersText.Text = string.Join(" · ", parts);
            CountersText.Foreground = (Brush)FindResource(p.BadFiles > 0 ? "WarnBrush" : "SubBrush");

            lock (p.Events)
            {
                if (p.EventsVersion != _eventsSeen)
                {
                    _eventsSeen = p.EventsVersion;
                    var list = p.Events.AsEnumerable().Reverse().ToList();
                    EventsList.ItemsSource = list;
                }
            }
        }

        private readonly System.Diagnostics.Stopwatch _phaseClock = new System.Diagnostics.Stopwatch();

        private void TaskbarProgress(double frac)
        {
            if (TaskbarItemInfo == null) TaskbarItemInfo = new System.Windows.Shell.TaskbarItemInfo();
            if (frac < 0) TaskbarItemInfo.ProgressState = System.Windows.Shell.TaskbarItemProgressState.Indeterminate;
            else
            {
                TaskbarItemInfo.ProgressState = _paused ? System.Windows.Shell.TaskbarItemProgressState.Paused : System.Windows.Shell.TaskbarItemProgressState.Normal;
                TaskbarItemInfo.ProgressValue = frac;
            }
            Title = frac >= 0 && _progress?.Phase != Phase.Done ? $"{(int)(frac * 100)} % · DropCopy" : "DropCopy";
        }

        private void TogglePause()
        {
            _paused = !_paused;
            if (_progress != null) _progress.Paused = _paused;
            UpdatePauseButton();
            RenderProgress();
        }

        private void UpdatePauseButton()
        {
            PauseIcon.Text = _paused ? "" : "";
            PauseLabel.Text = Loc.T(_paused ? "Btn.Resume" : "Btn.Pause");
        }

        private void CancelJob()
        {
            if (_jobCts == null || _jobCts.IsCancellationRequested) return;
            var r = MessageBox.Show(this,
                Loc.T("Run.CancelAsk"),
                "DropCopy", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
            _paused = false;
            _jobCts.Cancel();
            PhaseTitle.Text = Loc.T("Run.Stopping");
        }

        private void OnClosing(object sender, CancelEventArgs e)
        {
            if (_jobCts != null && !_jobCts.IsCancellationRequested && RunView.Visibility == Visibility.Visible)
            {
                var r = MessageBox.Show(this, Loc.T("Run.CloseAsk"), "DropCopy",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }
                _paused = false;
                _jobCts.Cancel();
            }
            _measureCts.Cancel();
        }

        // =====================================================================  report

        private void ShowReport()
        {
            HeaderSub.SetResourceReference(TextBlock.TextProperty, "L.App.Subtitle");
            if (TaskbarItemInfo != null) TaskbarItemInfo.ProgressState = System.Windows.Shell.TaskbarItemProgressState.None;
            Title = "DropCopy";
            RenderReport();
            ShowView(ReportView);
            SaveAutoReport();
        }

        /// <summary>Fills the report screen; also called again after a language switch.</summary>
        private void RenderReport()
        {
            var r = _report;
            var files = r.Files;
            int copied = files.Count(f => f.Status == FileStatus.Copied);
            int there = files.Count(f => f.Status == FileStatus.AlreadyThere);
            int recovered = files.Count(f => f.Status == FileStatus.Recovered);
            int rescued = files.Count(f => f.Status == FileStatus.Rescued);
            int failed = files.Count(f => f.Status == FileStatus.Failed);
            int verifyFailed = files.Count(f => f.Status == FileStatus.VerifyFailed);
            int pending = files.Count(f => f.Status == FileStatus.Pending);
            var problems = files.Where(ReportWriter.IsProblem).ToList();

            bool bad = r.FatalError != null || failed + verifyFailed + rescued > 0;
            string badge, icon, title;
            if (r.Cancelled) { badge = "WarnBrush"; icon = ""; title = Loc.T("Rep.Stopped"); }
            else if (r.FatalError != null && files.Count(f => f.Status != FileStatus.Pending) == 0) { badge = "DangerBrush"; icon = ""; title = Loc.T("Rep.NotDone"); }
            else if (bad || problems.Count > 0) { badge = "WarnBrush"; icon = ""; title = Loc.T("Rep.DoneProblems"); }
            else { badge = "OkBrush"; icon = ""; title = Loc.T(r.Mode == CopyMode.Move ? "Rep.Moved" : "Rep.Copied"); }
            ReportBadge.Background = (Brush)FindResource(badge);
            ReportIcon.Text = icon;
            ReportTitle.Text = title;

            var span = r.Finished - r.Started;
            long copiedBytes = files.Where(f => f.Status == FileStatus.Copied || f.Status == FileStatus.Recovered || f.Status == FileStatus.Rescued).Sum(f => f.Size);
            ReportSub.Text = (r.FatalError != null ? r.FatalError + "\n" : "") +
                             (r.DeadDrives.Count > 0 ? Loc.F("Rep.DiskDead", string.Join(", ", r.DeadDrives)) + "\n" : "") +
                             (r.HeldReads > 0 ? Loc.F("Rep.Held", r.HeldReads) + "\n" : "") +
                             $"{Fmt.Duration(span)} · {Fmt.Bytes(copiedBytes)}" +
                             (span.TotalSeconds > 1 ? " · " + Loc.F("Rep.Avg", Fmt.Speed(copiedBytes / span.TotalSeconds)) : "") +
                             $"\n{r.Destination}";

            var tiles = r.Mode == CopyMode.Convert ? new List<Tile>
            {
                new Tile(Loc.T("Tile.Converted"), Fmt.Count(copied), Loc.F("Tile.ConvertedSub", r.ConvertEngine ?? "—", ReportWriter.ConvertRate(r)), "OkBrush"),
                new Tile(Loc.T("Tile.There"), Fmt.Count(there), Loc.T("Tile.ConvThereSub"), "TextBrush"),
                new Tile(Loc.T("Tile.NotConverted"), Fmt.Count(failed + pending), failed + pending > 0 ? Loc.T("Tile.SeeList") : "—", failed + pending > 0 ? "DangerBrush" : "TextBrush"),
            } : new List<Tile>
            {
                new Tile(Loc.T("Tile.Copied"), Fmt.Count(copied), Fmt.Bytes(files.Where(f => f.Status == FileStatus.Copied).Sum(f => f.Size)), "OkBrush"),
                new Tile(Loc.T("Tile.There"), Fmt.Count(there), Loc.T("Tile.ThereSub"), "TextBrush"),
                new Tile(Loc.T("Tile.NotCopied"), Fmt.Count(failed + pending), failed + pending > 0 ? Loc.T("Tile.SeeList") : "—", failed + pending > 0 ? "DangerBrush" : "TextBrush"),
            };
            if (_jobOptions?.BadMode == BadFileMode.Rescue || rescued + recovered > 0)
            {
                tiles.Add(new Tile(Loc.T("Tile.Rescued"), Fmt.Count(rescued), rescued > 0 ? Loc.F("Tile.Zeros", Fmt.Bytes(files.Sum(f => f.UnreadableBytes))) : "—", rescued > 0 ? "WarnBrush" : "TextBrush"));
                tiles.Add(new Tile(Loc.T("Tile.Recovered"), Fmt.Count(recovered), Loc.T("Tile.RecoveredSub"), "TextBrush"));
            }
            if (_jobOptions?.VerifyHash == true || verifyFailed > 0)
                tiles.Add(new Tile(Loc.T("Tile.VerifyFailed"), Fmt.Count(verifyFailed), "SHA-256", verifyFailed > 0 ? "DangerBrush" : "TextBrush"));
            if (r.Mode != CopyMode.Convert && r.ConvertEngine != null)
            {
                tiles.Add(new Tile(Loc.T("Tile.Converted"), Fmt.Count(r.Converted), Loc.F("Tile.ConvertedSub", r.ConvertEngine, ReportWriter.ConvertRate(r)), "OkBrush"));
                if (r.ConvertFailed > 0) tiles.Add(new Tile(Loc.T("Tile.NotConverted"), Fmt.Count(r.ConvertFailed), Loc.T("Tile.SeeList"), "DangerBrush"));
            }
            if (r.Mode == CopyMode.Move)
                tiles.Add(new Tile(Loc.T("Tile.Deleted"), Fmt.Count(files.Count(f => f.SourceDeleted)), Loc.F("Tile.DeletedSub", r.RemovedSourceDirs.Count), "TextBrush"));
            foreach (var t in tiles) t.Brush = (Brush)FindResource(t.BrushKey);
            ReportTiles.ItemsSource = tiles;

            ProblemsTitle.Text = problems.Count > 0 ? Loc.F("Rep.ProblemsCount", Fmt.Count(problems.Count)) : Loc.T("Rep.ProblemsTitle");
            NoProblems.Visibility = problems.Count == 0 && r.SkippedFolders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var rows = problems.Select(f => new ProblemRow
            {
                Status = ReportWriter.StatusName(f.Status),
                Path = f.Source,
                Reason = ReportWriter.Reason(f),
                Brush = (Brush)FindResource(f.Status == FileStatus.Failed || f.Status == FileStatus.VerifyFailed || f.Status == FileStatus.Pending ? "DangerBrush"
                    : f.Status == FileStatus.Rescued ? "WarnBrush" : "SubBrush"),
            }).ToList();
            rows.AddRange(r.SkippedFolders.Select(d => new ProblemRow { Status = Loc.T("Rsn.FolderUnreadable"), Path = d, Reason = "", Brush = (Brush)FindResource("DangerBrush") }));
            ProblemsList.ItemsSource = rows;
            RetryBtn.IsEnabled = files.Any(f => f.Status == FileStatus.Failed || f.Status == FileStatus.VerifyFailed || f.Status == FileStatus.Pending);
        }

        // =====================================================================  language

        private void Lang_Click(object sender, RoutedEventArgs e)
        {
            LangPopup.IsOpen = false;
            if (!((sender as FrameworkElement)?.Tag is string code) || code == Loc.Language) return;
            Loc.Load(code);
            _settings.Language = code;
            _settings.Save();
        }

        /// <summary>Texts that the code writes (the XAML ones follow the resources on their own).</summary>
        private void RefreshTexts()
        {
            ModeChanged();
            BadModeChanged();
            RefreshFfmpegStatus();
            RefreshDestChips();
            RefreshSummary();
            RefreshDestInfo();
            UpdatePauseButton();
            foreach (var s in _sources) s.Refresh();
            if (RunView.Visibility == Visibility.Visible) { _lastPhase = Phase.Idle; RenderProgress(); }
            if (ReportView.Visibility == Visibility.Visible && _report != null) RenderReport();
        }

        /// <summary>Every job leaves its report in %APPDATA%\DropCopy\reports, even if nobody presses "Save".</summary>
        private void SaveAutoReport()
        {
            try
            {
                string dir = Path.Combine(Settings.Folder, "reports");
                Directory.CreateDirectory(dir);
                ReportWriter.Save(_report, Path.Combine(dir, $"DropCopy-{_report.Started:yyyyMMdd-HHmmss}.txt"));
            }
            catch { }
        }

        private void SaveReport()
        {
            var d = new Microsoft.Win32.SaveFileDialog
            {
                Title = Loc.T("Rep.SaveTitle"),
                FileName = $"{Loc.T("Rep.SaveName")}-{_report.Started:yyyy-MM-dd-HHmm}",
                Filter = Loc.T("Rep.FilterTxt") + "|" + Loc.T("Rep.FilterCsv"),
                InitialDirectory = Directory.Exists(_report.Destination) ? _report.Destination : null,
            };
            if (d.ShowDialog(this) != true) return;
            try { ReportWriter.Save(_report, d.FileName); }
            catch (Exception ex) { MessageBox.Show(this, Loc.F("Rep.SaveFailed", ex.Message), "DropCopy"); }
        }

        private void RetryProblems()
        {
            var again = _report.Files.Where(f => f.Status == FileStatus.Failed || f.Status == FileStatus.VerifyFailed || f.Status == FileStatus.Pending).ToList();
            if (again.Count == 0) return;
            StartJob(again);
        }

        private static void OpenFolder(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && Directory.Exists(path)) Process.Start("explorer.exe", "\"" + path + "\""); } catch { }
        }

        // =====================================================================  updates

        private async Task AutoCheckUpdatesAsync()
        {
            if (!_settings.CheckUpdatesWeekly || (DateTime.Now - _settings.LastUpdateCheck).TotalDays < 7) return;
            await CheckUpdatesAsync(manual: false);
        }

        private async Task CheckUpdatesAsync(bool manual)
        {
            CheckUpdatesBtn.IsEnabled = false;
            try
            {
                _settings.LastUpdateCheck = DateTime.Now;
                _settings.Save();
                var ct = new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token;

                Updater.AppUpdate app = null;
                try { app = await Updater.LatestAppAsync(ct); } catch { }
                if (app != null && (manual || app.Version != _settings.IgnoredAppVersion))
                {
                    OfferUpdate(Loc.F("Upd.AppNew", app.Version, Updater.AppVersion.ToString(3)), async () => await InstallAppAsync(app), app.Version, isApp: true);
                    return;
                }

                string exe = Ffmpeg.Find();
                string have = Ffmpeg.Version(exe);
                string latest = null;
                try { latest = await Updater.LatestFfmpegAsync(ct); } catch (Exception ex) { if (manual) { ShowInfo(Loc.F("Upd.CheckFailed", ex.Message)); return; } }
                if (latest != null && Updater.IsNewer(latest, have) && (manual || latest != _settings.IgnoredFfmpegVersion))
                {
                    OfferUpdate(have == null
                            ? Loc.F("Upd.FfmpegMissing", latest)
                            : Loc.F("Upd.FfmpegNew", latest, have),
                        async () => await InstallFfmpegAsync(), latest, isApp: false);
                    return;
                }
                if (manual) ShowInfo(Loc.F("Upd.UpToDate", Updater.AppVersion.ToString(3)) + (have != null ? Loc.F("Upd.UpToDateFf", have) : ""));
            }
            finally { CheckUpdatesBtn.IsEnabled = true; }
        }

        private string _offeredVersion;
        private bool _offeredIsApp;

        private void OfferUpdate(string text, Func<Task> action, string version, bool isApp)
        {
            _updateAction = action; _offeredVersion = version; _offeredIsApp = isApp;
            UpdateText.Text = text;
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateNowBtn.Visibility = Visibility.Visible;
            UpdateNowBtn.IsEnabled = true;
            UpdateLaterBtn.Content = Loc.T("Common.Later");
            UpdateBanner.Visibility = Visibility.Visible;
        }

        private void ShowInfo(string text)
        {
            _updateAction = null;
            UpdateText.Text = text;
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateNowBtn.Visibility = Visibility.Collapsed;
            UpdateLaterBtn.Content = Loc.T("Common.Close");
            UpdateBanner.Visibility = Visibility.Visible;
        }

        private void DismissUpdate()
        {
            _updateCts?.Cancel();
            if (_updateAction != null && _offeredVersion != null)
            {
                if (_offeredIsApp) _settings.IgnoredAppVersion = _offeredVersion; else _settings.IgnoredFfmpegVersion = _offeredVersion;
                _settings.Save();
            }
            UpdateBanner.Visibility = Visibility.Collapsed;
        }

        private async Task InstallFfmpegAsync()
        {
            _updateCts = new CancellationTokenSource();
            UpdateNowBtn.IsEnabled = false;
            UpdateLaterBtn.Content = Loc.T("Common.Cancel");
            UpdateProgress.Visibility = Visibility.Visible;
            UpdateProgress.IsIndeterminate = true;
            try
            {
                await Updater.InstallFfmpegAsync((done, total) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    UpdateProgress.IsIndeterminate = total <= 0;
                    if (total > 0) { UpdateProgress.Maximum = total; UpdateProgress.Value = done; }
                    UpdateText.Text = Loc.F("Upd.Downloading", total > 0 ? Loc.F("Run.Of", Fmt.Bytes(done), Fmt.Bytes(total)) : Fmt.Bytes(done));
                })), _updateCts.Token);
                RefreshFfmpegStatus();
                _updateAction = null;
                ShowInfo(Loc.F("Upd.FfDone", Ffmpeg.Version(Ffmpeg.Find())));
            }
            catch (OperationCanceledException) { UpdateBanner.Visibility = Visibility.Collapsed; }
            catch (Exception ex) { ShowInfo(Loc.F("Upd.FfFailed", ex.Message)); }
        }

        private async Task InstallAppAsync(Updater.AppUpdate app)
        {
            if (RunView.Visibility == Visibility.Visible) { ShowInfo(Loc.T("Upd.WaitJob")); return; }
            _updateCts = new CancellationTokenSource();
            UpdateNowBtn.IsEnabled = false;
            UpdateLaterBtn.Content = Loc.T("Common.Cancel");
            UpdateProgress.Visibility = Visibility.Visible;
            try
            {
                string setup = await Updater.DownloadAppAsync(app, (done, total) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (total > 0) { UpdateProgress.Maximum = total; UpdateProgress.Value = done; }
                    UpdateText.Text = Loc.F("Upd.DownloadingApp", app.Version, Fmt.Bytes(done));
                })), _updateCts.Token);
                Process.Start(setup, "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS");
                Application.Current.Shutdown();
            }
            catch (OperationCanceledException) { UpdateBanner.Visibility = Visibility.Collapsed; }
            catch (Exception ex) { ShowInfo(Loc.F("Upd.AppFailed", ex.Message)); }
        }

        // =====================================================================  view models

        public class SourceVM : INotifyPropertyChanged
        {
            public SourceItem Item { get; }
            public SourceVM(SourceItem item) { Item = item; }
            public string Glyph => Item.IsFile ? "" : IsDrive ? "" : "";
            private bool IsDrive => Item.Path.EndsWith(":\\");
            public string Name => Item.TargetName;
            public string Location => Item.Path;
            public string SizeText => Item.Error != null ? Loc.T("Src.Error") : Fmt.Bytes(Item.Bytes);
            public string FilesText => Item.Error ?? (Item.Scanning ? Fmt.Files(Item.Files) + "…" : Fmt.Files(Item.Files));
            public event PropertyChangedEventHandler PropertyChanged;
            public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }

        public class DestChip { public string Glyph { get; set; } public string Label { get; set; } public string Sub { get; set; } public string Path { get; set; } }
        public class PhaseStep { public string Text { get; set; } public Brush Back { get; set; } public Brush Fore { get; set; } }
        public class ProblemRow { public string Status { get; set; } public string Path { get; set; } public string Reason { get; set; } public Brush Brush { get; set; } }

        public class Tile
        {
            public Tile(string label, string value, string sub, string brushKey) { Label = label; Value = value; Sub = sub; BrushKey = brushKey; }
            public string Label { get; set; }
            public string Value { get; set; }
            public string Sub { get; set; }
            public string BrushKey;
            public Brush Brush { get; set; }
        }

        /// <summary>Speed over the last ten seconds: steady enough to read, quick enough to follow a slow card.</summary>
        private class SpeedMeter
        {
            private readonly Queue<KeyValuePair<DateTime, long>> _samples = new Queue<KeyValuePair<DateTime, long>>();
            public void Reset() => _samples.Clear();
            public double Add(long bytes)
            {
                var now = DateTime.UtcNow;
                _samples.Enqueue(new KeyValuePair<DateTime, long>(now, bytes));
                while (_samples.Count > 2 && (now - _samples.Peek().Key).TotalSeconds > 10) _samples.Dequeue();
                var first = _samples.Peek();
                double secs = (now - first.Key).TotalSeconds;
                return secs < 1 ? 0 : (bytes - first.Value) / secs;
            }
        }
    }
}
