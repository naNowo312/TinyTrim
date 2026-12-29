// The window: glues the timeline, preview and FFmpeg engine together.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

[assembly: AssemblyTitle("TinyTrim")]
[assembly: AssemblyVersion("1.1.0.0")]

namespace TinyTrim
{
    class App
    {
        [STAThread]
        static void Main(string[] args)
        {
            var app = new Application();
            app.DispatcherUnhandledException += (s, e) =>
            {
                MessageBox.Show(e.Exception.Message, "TinyTrim", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            if (!Engine.FindTools())
            {
                MessageBox.Show("TinyTrim needs FFmpeg, which wasn't found.\n\nInstall it by running this in a terminal, then start TinyTrim again:\n\nwinget install Gyan.FFmpeg\n\nOr put ffmpeg.exe and ffprobe.exe next to TinyTrim.exe.",
                    "TinyTrim", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            app.Run(new App(args.Length > 0 ? args[0] : null).window);
        }

        readonly Window window;
        readonly Image picture;
        readonly UIElement hint, root;       // root takes the keyboard when no control should have it
        readonly Button playButton, openButton, saveButton, showButton;
        readonly TextBlock playIcon, lengthText, status;
        readonly TextBox startBox, endBox;
        readonly CheckBox fastBox;
        readonly ProgressBar progress;
        readonly Timeline timeline = new Timeline();
        readonly DispatcherTimer hintTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };

        VideoInfo video;
        double start, end, position;           // seconds; position is the start time of the frame on screen
        CancellationTokenSource playing, saving;
        bool opening, closeWhenSaved;
        double? wantedStill;
        bool stillBusy;
        string savedPath;

        T Get<T>(string name) where T : class { return (T)window.FindName(name); }

        App(string file)
        {
            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("ui.xaml"))
                window = (Window)XamlReader.Load(xaml);
            picture = Get<Image>("Picture"); hint = Get<UIElement>("Hint"); root = Get<UIElement>("Root");
            playButton = Get<Button>("PlayButton"); openButton = Get<Button>("OpenButton");
            saveButton = Get<Button>("SaveButton"); showButton = Get<Button>("ShowButton");
            playIcon = Get<TextBlock>("PlayIcon"); lengthText = Get<TextBlock>("LengthText"); status = Get<TextBlock>("Status");
            startBox = Get<TextBox>("StartBox"); endBox = Get<TextBox>("EndBox");
            fastBox = Get<CheckBox>("FastBox"); progress = Get<ProgressBar>("Progress");
            Get<Border>("TimelineHost").Child = timeline;

            OnClick(Get<Button>("OpenBig"), BrowseOpen);
            OnClick(openButton, BrowseOpen);
            OnClick(playButton, TogglePlay);
            OnClick(saveButton, () => { if (saving != null) saving.Cancel(); else Save(); });
            OnClick(showButton, () => Process.Start("explorer.exe", "/select,\"" + savedPath + "\""));
            OnClick(fastBox, ShowHelp);
            var menuBox = Get<CheckBox>("MenuBox");
            RightClickMenu.FollowExe();
            menuBox.IsChecked = RightClickMenu.IsOn;
            RoutedEventHandler menuChanged = (s, e) =>    // not Click: screen readers can toggle without one
            {
                if (menuBox.IsChecked == RightClickMenu.IsOn) return;
                try { RightClickMenu.Set(menuBox.IsChecked == true); }
                finally { menuBox.IsChecked = RightClickMenu.IsOn; }    // always shows what is really set
                root.Focus();
            };
            menuBox.Checked += menuChanged;
            menuBox.Unchecked += menuChanged;
            timeline.Dragged += OnDragged;
            hintTimer.Tick += (s, e) => { hintTimer.Stop(); ShowFastHint(); };
            SetupTimeBox(startBox, SetStart);
            SetupTimeBox(endBox, SetEnd);

            window.PreviewKeyDown += OnKey;
            window.MouseDown += (s, e) => root.Focus();    // clicking away finishes typing in a time box
            window.DragOver += (s, e) =>
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && saving == null ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            window.Drop += (s, e) =>
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length > 0) Open(files[0]);
            };
            window.Closing += OnClosing;
            window.Loaded += (s, e) => { root.Focus(); if (file != null) Open(Path.GetFullPath(file)); };
            Refresh();
        }

        // Buttons hand the keyboard back to the window, so Space keeps meaning "play".
        void OnClick(ButtonBase b, Action action) { b.Click += (s, e) => { root.Focus(); action(); }; }

        // ---------------------------------------------------------------- opening

        void BrowseOpen()
        {
            if (saving != null) return;
            var d = new OpenFileDialog
            {
                Filter = "Videos|*.mp4;*.mov;*.m4v;*.mkv;*.webm;*.avi;*.wmv;*.ts;*.mts;*.m2ts;*.mpg;*.mpeg;*.flv;*.3gp;*.vob;*.ogv|All files|*.*"
            };
            bool chosen = d.ShowDialog(window) == true;
            root.Focus();
            if (chosen) Open(d.FileName);
        }

        async void Open(string path)
        {
            if (opening || saving != null) return;
            opening = true;
            StopPlaying();
            Say("Opening " + Path.GetFileName(path) + "…");
            string error = null;
            VideoInfo v = null;
            try { v = await Task.Run(() => Engine.Probe(path)); }
            catch (Exception x) { error = x.Message; }
            opening = false;
            if (v == null)
            {
                Say("");
                MessageBox.Show(window, Path.GetFileName(path) + "\n\n" + error, "TinyTrim", MessageBoxButton.OK, MessageBoxImage.Warning);
                ShowHelp();
                return;
            }
            video = v;
            start = 0;
            end = v.Duration;
            picture.Source = null;
            hint.Visibility = Visibility.Collapsed;
            window.Title = Path.GetFileName(path) + " – TinyTrim";
            Seek(0);
            ShowHelp();
        }

        // ---------------------------------------------------------------- time and selection

        double Frame { get { return video.Frame; } }
        double Floor(double t) { return Math.Max(0, Math.Floor(t * video.Fps + 0.01) / video.Fps); }
        double Round(double t) { return Math.Max(0, Math.Round(t * video.Fps) / video.Fps); }
        double LastFrame { get { return Math.Max(0, Math.Ceiling(video.Duration * video.Fps - 0.01) - 1) / video.Fps; } }
        double LastSelected { get { return end >= video.Duration - Frame / 2 ? LastFrame : Math.Max(start, end - Frame); } }

        void SetStart(double t)
        {
            start = Math.Max(0, Math.Min(Round(t), LastSelected));
            Seek(start);
            SelectionChanged();
        }

        void SetEnd(double t)
        {
            t = Math.Max(Round(t), start + Frame);
            end = t >= video.Duration - Frame / 2 ? video.Duration : t;
            Seek(LastSelected);    // show the last frame that will be kept
            SelectionChanged();
        }

        void SelectionChanged()
        {
            if (saving != null) return;
            if (savedPath != null) ShowHelp();
            else if (fastBox.IsChecked == true) { hintTimer.Stop(); hintTimer.Start(); }
        }

        void OnDragged(Grip grip, double t)
        {
            if (video == null) return;
            if (grip == Grip.Start) SetStart(t);
            else if (grip == Grip.End) SetEnd(t);
            else Seek(Floor(t));
        }

        void SetupTimeBox(TextBox box, Action<double> set)
        {
            Action apply = () =>
            {
                double t;
                // Unchanged text is left alone: it is rounded, the real value isn't.
                if (video != null && box.Text != Format(box == startBox ? start : end) && TryParse(box.Text, out t)) set(t);
                Refresh();
            };
            box.LostKeyboardFocus += (s, e) => apply();
            box.GotKeyboardFocus += (s, e) => box.Dispatcher.BeginInvoke(new Action(box.SelectAll), DispatcherPriority.Input);
            box.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape) box.Text = Format(box == startBox ? start : end);
                if (e.Key == Key.Enter || e.Key == Key.Escape) { root.Focus(); e.Handled = true; }
            };
        }

        public static string Format(double t)
        {
            long ms = (long)Math.Round(t * 1000);
            long s = ms / 1000, m = s / 60, h = m / 60;
            return (h > 0 ? h + ":" + (m % 60).ToString("00") : m.ToString()) + ":" + (s % 60).ToString("00") + "." + (ms % 1000).ToString("000");
        }

        /// <summary>Accepts 83.5, 1:23.5 and 0:01:23.5 (a comma works as the decimal point too).</summary>
        public static bool TryParse(string text, out double t)
        {
            t = 0;
            var parts = text.Trim().Replace(',', '.').Split(':');
            if (parts.Length > 3) return false;
            foreach (var p in parts)
            {
                double x;
                if (!double.TryParse(p, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out x)) return false;
                t = t * 60 + x;
            }
            return true;
        }

        // ---------------------------------------------------------------- preview

        void Seek(double t)
        {
            StopPlaying();
            position = Math.Max(0, Math.Min(t, LastFrame));
            Refresh();
            wantedStill = position;
            if (!stillBusy) LoadStills();
        }

        // While dragging, requests come faster than frames can be decoded: always go for the newest, skip the rest.
        async void LoadStills()
        {
            stillBusy = true;
            while (wantedStill != null)
            {
                double t = wantedStill.Value;
                wantedStill = null;
                var v = video;
                int w, h;
                Engine.FitSize(v, 1280, 720, out w, out h);
                byte[] pixels = null;
                try { pixels = await Task.Run(() => Engine.Still(v, t, w, h, CancellationToken.None)); }
                catch (Exception x) { Say("Couldn't show this frame: " + x.Message); }
                if (pixels != null && v == video && playing == null) Show(pixels, w, h);
            }
            stillBusy = false;
        }

        void Show(byte[] pixels, int w, int h)
        {
            var b = picture.Source as WriteableBitmap;
            if (b == null || b.PixelWidth != w || b.PixelHeight != h)
                picture.Source = b = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
            b.WritePixels(new Int32Rect(0, 0, w, h), pixels, w * 4, 0);
        }

        void StopPlaying()
        {
            if (playing == null) return;
            playing.Cancel();
            playing = null;
            Refresh();
        }

        async void TogglePlay()
        {
            if (video == null || opening) return;
            if (playing != null) { Seek(Floor(position)); return; }

            if (position >= LastFrame - Frame / 2 || Math.Abs(position - LastSelected) < Frame / 2) position = start;
            double from = position, to = from < end - Frame / 2 ? end : video.Duration;
            var v = video;
            var me = playing = new CancellationTokenSource();
            int w, h;
            Engine.FitSize(v, 960, 540, out w, out h);
            Refresh();
            string error = null;
            try
            {
                await Task.Run(() => Player.Play(v, from, to, w, h, (pixels, t) =>
                    window.Dispatcher.Invoke(() =>
                    {
                        if (me.IsCancellationRequested) return;
                        Show(pixels, w, h);
                        position = t;
                        Refresh();
                    }, DispatcherPriority.Render, me.Token), me.Token));
            }
            catch (OperationCanceledException) { }
            catch (Exception x) { error = x.Message; }
            if (playing != me) return;          // paused or moved elsewhere meanwhile
            Seek(to >= end - Frame / 2 && from < end - Frame / 2 ? LastSelected : LastFrame);
            if (error != null) Say("Playback stopped: " + error);
        }

        // ---------------------------------------------------------------- saving

        async void Save()
        {
            if (video == null || saving != null || opening) return;
            Seek(Floor(position));
            var v = video;
            bool fast = fastBox.IsChecked == true;
            string ext = Engine.OutputExt(v, fast), folder = Path.GetDirectoryName(v.Path), name = Path.GetFileNameWithoutExtension(v.Path) + "_trim";
            string suggestion = name;
            for (int n = 2; File.Exists(Path.Combine(folder, suggestion + ext)); n++) suggestion = name + n;

            var d = new SaveFileDialog { InitialDirectory = folder, FileName = suggestion + ext, DefaultExt = ext, Filter = "Video (*" + ext + ")|*" + ext };
            bool chosen = d.ShowDialog(window) == true;
            root.Focus();
            if (!chosen) return;
            string output = d.FileName;
            if (!string.Equals(Path.GetExtension(output), ext, StringComparison.OrdinalIgnoreCase))
            {
                output += ext;
                if (File.Exists(output) && MessageBox.Show(window, Path.GetFileName(output) + " already exists. Replace it?", "TinyTrim",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            }

            double from = start, to = end;
            var me = saving = new CancellationTokenSource();
            savedPath = null;
            hintTimer.Stop();
            progress.Value = 0;
            Say("Saving " + Path.GetFileName(output) + "…");
            Refresh();
            string error = null;
            double length = 0;
            try
            {
                length = await Task.Run(() => Engine.Trim(v, from, to, fast, output,
                    p => window.Dispatcher.BeginInvoke(new Action(() => progress.Value = p)), me.Token));
            }
            catch (OperationCanceledException) { error = ""; }
            catch (Exception x) { error = x.Message; }
            saving = null;
            if (closeWhenSaved) { window.Close(); return; }

            if (error == null) savedPath = output;
            Refresh();
            if (error == null) Say("Saved " + Path.GetFileName(output) + " (" + Format(length) + ")");
            else if (error == "") Say("Cancelled. Nothing was saved.");
            else
            {
                Say("Not saved.");
                MessageBox.Show(window, error, "TinyTrim", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        void OnClosing(object sender, CancelEventArgs e)
        {
            if (saving != null)
            {
                e.Cancel = true;    // close once FFmpeg has stopped and the unfinished file is gone
                if (closeWhenSaved || MessageBox.Show(window, "A video is still being saved. Stop and close?", "TinyTrim",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                if (saving == null) { window.Dispatcher.BeginInvoke(new Action(window.Close)); return; }   // finished while asking
                closeWhenSaved = true;
                saving.Cancel();
                return;
            }
            StopPlaying();
        }

        // ---------------------------------------------------------------- keyboard, labels

        void OnKey(object sender, KeyEventArgs e)
        {
            bool ctrl = Keyboard.Modifiers == ModifierKeys.Control, shift = Keyboard.Modifiers == ModifierKeys.Shift;
            if (ctrl && e.Key == Key.O) { BrowseOpen(); e.Handled = true; return; }
            if (ctrl && e.Key == Key.S) { root.Focus(); Save(); e.Handled = true; return; }
            if (video == null || Keyboard.FocusedElement is TextBox || (Keyboard.Modifiers != ModifierKeys.None && !shift)) return;
            if (e.Key == Key.Space && Keyboard.FocusedElement is ButtonBase) return;    // reached with Tab: Space presses it

            switch (e.Key)
            {
                case Key.Space: if (!e.IsRepeat) TogglePlay(); break;
                case Key.Left: Seek(Floor(position) - (shift ? 1 : Frame)); break;
                case Key.Right: Seek(Floor(position) + (shift ? 1 : Frame)); break;
                case Key.Home: Seek(start); break;
                case Key.End: Seek(LastSelected); break;
                case Key.I: SetStartHere(); break;
                case Key.O: SetEndHere(); break;
                default: return;
            }
            e.Handled = true;
        }

        void SetStartHere()
        {
            double t = Floor(position);
            if (t >= end - Frame / 2) end = video.Duration;
            SetStart(t);
        }

        void SetEndHere()
        {
            double t = Floor(position) + Frame;
            if (t <= start + Frame / 2) start = 0;
            SetEnd(t);
        }

        void Refresh()
        {
            bool loaded = video != null;
            playButton.IsEnabled = startBox.IsEnabled = endBox.IsEnabled = fastBox.IsEnabled = saveButton.IsEnabled = loaded;
            openButton.IsEnabled = saving == null;
            fastBox.IsEnabled = loaded && saving == null;
            openButton.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
            saveButton.Content = saving != null ? "Cancel" : "Save…";
            progress.Visibility = saving != null ? Visibility.Visible : Visibility.Collapsed;
            showButton.Visibility = savedPath != null ? Visibility.Visible : Visibility.Collapsed;
            playIcon.Text = playing != null ? "\uE769" : "\uE768";
            if (!loaded) return;

            if (!startBox.IsKeyboardFocused) startBox.Text = Format(start);
            if (!endBox.IsKeyboardFocused) endBox.Text = Format(end);
            lengthText.Text = "Length " + Format(end - start) + "   Now " + Format(position);
            timeline.Duration = video.Duration;
            timeline.Start = start;
            timeline.End = end;
            timeline.Position = position;
            timeline.InvalidateVisual();
        }

        void Say(string text) { status.Text = text; }

        void ShowHelp()
        {
            savedPath = null;
            Refresh();
            if (video == null) Say("");
            else if (fastBox.IsChecked == true) ShowFastHint();
            else Say("Drag the yellow handles.  Space plays,  ← → step one frame,  I / O set start / end here.");
        }

        async void ShowFastHint()
        {
            if (video == null || saving != null || fastBox.IsChecked != true) return;
            var v = video;
            double s = start, real = await Task.Run(() => Engine.Snap(v, s, true));
            if (v != video || s != start || saving != null || savedPath != null || fastBox.IsChecked != true) return;
            Say(s - real < v.Frame / 2 ? "Fast cut: starts exactly at your start point."
                : "Fast cut: will start at " + Format(real) + ", " + (s - real).ToString("0.0", CultureInfo.InvariantCulture) + " s early. Untick it for an exact start.");
        }
    }
}
