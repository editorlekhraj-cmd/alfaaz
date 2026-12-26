using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Alfaaz")]
[assembly: AssemblyVersion("1.0.0.0")]

/// <summary>Passes pictures to reader.py, which stays loaded so each read is quick. Nothing leaves the PC.</summary>
static class Reader
{
    static Process helper;
    static StreamWriter ask;
    static Task ready;
    static readonly SemaphoreSlim turn = new SemaphoreSlim(1); // one question at a time, so answers are not mixed up

    /// <summary>Starts the helper if it is not running.</summary>
    public static void Start()
    {
        if (helper != null && !helper.HasExited) return;
        string python = App.Folder + "\\runtime\\python.exe", script = App.Folder + "\\src\\reader.py";
        foreach (string file in new[] { python, script })
            if (!File.Exists(file)) throw new InvalidOperationException("Missing file:\n" + file + "\nKeep Alfaaz.exe together with its folders.");
        helper = Process.Start(new ProcessStartInfo(python, "-B \"" + script + "\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 });
        ask = new StreamWriter(helper.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
        ready = Answer(60);
    }

    static async Task<string> Answer(int seconds)
    {
        var line = helper.StandardOutput.ReadLineAsync();
        if (await Task.WhenAny(line, Task.Delay(seconds * 1000)) == line && line.Result != null) return line.Result;
        Stop();
        throw new InvalidOperationException("The text reader stopped. Try again.");
    }

    public static void Stop()
    {
        if (helper != null && !helper.HasExited) helper.Kill();
        helper = null;
    }

    static async Task<string> Ask(string question)
    {
        await turn.WaitAsync();
        try
        {
            Start();
            await ready;
            await ask.WriteLineAsync(question);
            var answer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, string>>(await Answer(30));
            if (answer.ContainsKey("error")) throw new InvalidOperationException(answer["error"]);
            return answer["text"].Replace("\n", Environment.NewLine);
        }
        finally { turn.Release(); }
    }

    public static async Task<string> Read(Drawing.Bitmap picture)
    {
        string file = Path.Combine(Path.GetTempPath(), "alfaaz-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            picture.Save(file, Drawing.Imaging.ImageFormat.Png);
            return await Ask(file);
        }
        finally { File.Delete(file); }
    }

    /// <summary>Hindi text in everyday Roman spelling.</summary>
    public static Task<string> Roman(string hindi) { return Ask("roman " + new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(hindi)); }
}

/// <summary>Turns speech into text, offline: from what the PC is playing, or from a video file.</summary>
class Speech
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class DeviceList { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDeviceList { void Skip(); void GetDefault(int flow, int role, out IDevice device); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevice { void Activate(ref Guid id, int context, IntPtr options, [MarshalAs(UnmanagedType.IUnknown)] out object client); }
    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IClient
    {
        void Initialize(int mode, int flags, long buffer, long period, IntPtr format, IntPtr session);
        void Skip1(); void Skip2(); void Skip3(); void Skip4();
        void GetMixFormat(out IntPtr format);
        void Skip5();
        void Start(); void Stop(); void Reset(); void Skip6();
        void GetService(ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }
    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICapture
    {
        void GetBuffer(out IntPtr data, out int frames, out int flags, IntPtr position, IntPtr time);
        void ReleaseBuffer(int frames);
        void GetNextPacketSize(out int frames);
    }

    public static readonly string Program = App.Folder + "\\runtime\\ffmpeg.exe", Model = App.Folder + "\\models\\speech.bin";
    readonly string video; // the user's own file: only ever read
    readonly string recorded = Path.Combine(Path.GetTempPath(), "alfaaz-" + Guid.NewGuid().ToString("N") + ".wav");
    readonly string raw, voice, pieces;
    const int Rate = 16000, PieceSeconds = 15;
    readonly Task recording;
    volatile bool stop, cancelled;
    /// <summary>Loudness of the last moment heard, how much is written (0 to 1), and the outline of the whole sound once known.</summary>
    public volatile float Level, Progress;
    public volatile float[] Shape;
    int pieceCount;
    float loudest;
    double seconds;
    Process writer;

    public Speech() : this(null) { recording = Task.Run(() => Record()); }
    public Speech(string video) { this.video = video; raw = recorded + ".raw"; voice = recorded + ".voice"; pieces = recorded + ".pieces.wav"; recording = Task.FromResult(0); }

    void Record()
    {
        IDevice device; object o; IntPtr format; int frames, flags; IntPtr data;
        ((IDeviceList)new DeviceList()).GetDefault(0, 0, out device); // the speakers or headphones in use
        var id = typeof(IClient).GUID;
        device.Activate(ref id, 23, IntPtr.Zero, out o);
        var client = (IClient)o;
        client.GetMixFormat(out format);
        int channels = Marshal.ReadInt16(format, 2), rate = Marshal.ReadInt32(format, 4);
        if (Marshal.ReadInt16(format, 14) != 32) throw new InvalidOperationException("This sound device is not supported.");
        client.Initialize(0, 0x20000 /* loopback: what is played, not the microphone */, 10000000, 0, format, IntPtr.Zero);
        Marshal.FreeCoTaskMem(format);
        id = typeof(ICapture).GUID;
        client.GetService(ref id, out o);
        var capture = (ICapture)o;
        using (var wav = new BinaryWriter(File.Create(recorded)))
        {
            Header(wav, rate, 0);
            client.Start();
            long total = 0;
            bool last;
            do
            {
                last = stop;
                Thread.Sleep(50);
                float peak = 0;
                for (capture.GetNextPacketSize(out frames); frames > 0; capture.GetNextPacketSize(out frames))
                {
                    capture.GetBuffer(out data, out frames, out flags, IntPtr.Zero, IntPtr.Zero);
                    var samples = new float[frames * channels];
                    if ((flags & 2 /* silent */) == 0) Marshal.Copy(data, samples, 0, samples.Length);
                    capture.ReleaseBuffer(frames);
                    for (int i = 0; i < samples.Length; i += channels)
                    {
                        float mix = 0;
                        for (int c = 0; c < channels; c++) mix += samples[i + c] / channels;
                        peak = Math.Max(peak, Math.Abs(mix));
                        wav.Write((short)(Math.Max(-1, Math.Min(1, mix)) * 32767));
                    }
                    total += frames;
                }
                loudest = Math.Max(loudest, peak);
                Level = peak;
            } while (!last);
            client.Stop();
            seconds = (double)total / rate;
            wav.Seek(0, SeekOrigin.Begin);
            Header(wav, rate, (int)total * 2);
        }
    }

    static void Header(BinaryWriter wav, int rate, int size)
    {
        wav.Write(Encoding.ASCII.GetBytes("RIFF")); wav.Write(36 + size); wav.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        wav.Write(16); wav.Write((short)1); wav.Write((short)1); wav.Write(rate); wav.Write(rate * 2); wav.Write((short)2); wav.Write((short)16);
        wav.Write(Encoding.ASCII.GetBytes("data")); wav.Write(size);
    }

    /// <summary>Stops recording and returns the words. Empty if there were none, null if cancelled.</summary>
    public async Task<string> Finish()
    {
        try
        {
            stop = true;
            await recording;
            if (video == null ? loudest < 0.001 || seconds < 0.5 : cancelled) return cancelled ? null : "";
            if (video != null) await CheckSound();
            if (!cancelled) await Prepare();
            string text = await Write("auto");
            // Spoken Hindi is sometimes taken for Urdu and written in Arabic letters.
            if (!cancelled && text.Any(c => c >= '\u0600' && c <= '\u06FF')) text = await Write("hi");
            return cancelled ? null : text;
        }
        finally { DeleteFiles(); }
    }

    async Task<string[]> Run(string arguments)
    {
        writer = Process.Start(new ProcessStartInfo(Program, "-nostdin -hide_banner " + arguments)
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(Model), RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 });
        if (cancelled) Kill();
        var errors = Errors(writer.StandardError);
        string output = await writer.StandardOutput.ReadToEndAsync();
        return new[] { output, await errors };
    }

    void DeleteFiles() { foreach (string f in new[] { recorded, raw, voice, pieces }) File.Delete(f); }

    /// <summary>What went wrong, if anything. Progress lines in between are taken out and used.</summary>
    async Task<string> Errors(StreamReader from)
    {
        var errors = new StringBuilder();
        for (string line; (line = await from.ReadLineAsync()) != null;)
        {
            var at = Regex.Match(line, @"^out_time=(\d+):(\d+):(\d+)");
            // The time is that of the piece being read now, so the ones before it are written.
            if (at.Success && pieceCount > 0) Progress = Math.Min(1, Math.Max(0, (float)Math.Round((int.Parse(at.Groups[1].Value) * 3600 + int.Parse(at.Groups[2].Value) * 60 + int.Parse(at.Groups[3].Value)) / (double)PieceSeconds) - 1) / pieceCount);
            else if (!Regex.IsMatch(line, @"^\w+=\s*\S*$")) errors.AppendLine(line);
        }
        return errors.ToString();
    }

    async Task CheckSound()
    {
        string about = (await Run("-i \"" + video + "\""))[1];
        if (cancelled) return;
        if (!about.Contains("Stream #")) throw new InvalidOperationException("This file could not be opened as a video.");
        if (!about.Contains("Audio:")) throw new InvalidOperationException("This video has no sound.");
    }

    /// <summary>
    /// Given long speech, the model repeats itself and makes up numbers. So the sound is cut into pieces it reads one by one,
    /// each cut where the voice pauses and filled up with silence to exactly PieceSeconds. Pauses are looked for in the
    /// voice frequencies only, otherwise music hides them and words are cut in two.
    /// </summary>
    async Task Prepare()
    {
        string[] result = await Run("-v error -y -i \"" + (video ?? recorded) + "\" -map 0:a:0 -ac 1 -ar " + Rate + " -f s16le \"" + raw + "\" -map 0:a:0 -ac 1 -ar " + Rate + " -af highpass=f=1000,highpass=f=1000,lowpass=f=4000 -f s16le \"" + voice + "\"");
        writer.WaitForExit();
        if (cancelled) return;
        if (writer.ExitCode != 0) throw new InvalidOperationException("The sound could not be read.\n" + result[1]);
        await Task.Run(() =>
        {
            // shortcut: all sound is held in memory, about 350 MB an hour; read in parts if anyone needs many hours
            byte[] bytes = File.ReadAllBytes(raw);
            Shape = Outline(bytes);
            byte[] voiceBytes = File.ReadAllBytes(voice);
            var sound = new short[bytes.Length / 2];
            Buffer.BlockCopy(voiceBytes, 0, sound, 0, Math.Min(voiceBytes.Length, sound.Length * 2));
            using (var wav = new BinaryWriter(File.Create(pieces)))
            {
                Header(wav, Rate, 0);
                int size = 0;
                pieceCount = 0;
                foreach (int[] piece in Cut(sound))
                {
                    pieceCount++;
                    wav.Write(bytes, piece[0] * 2, piece[1] * 2);
                    int fill = PieceSeconds * Rate - piece[1];
                    wav.Write(new byte[fill * 2]);
                    size += PieceSeconds * Rate * 2;
                }
                wav.Seek(0, SeekOrigin.Begin);
                Header(wav, Rate, size);
            }
        });
    }

    static float[] Outline(byte[] bytes)
    {
        var shape = new float[Wave.Bars];
        long samples = bytes.Length / 2;
        for (long i = 0; i < samples; i += 7) // every 7th sample is plenty for a picture
        {
            int bar = (int)(i * Wave.Bars / samples);
            shape[bar] = Math.Max(shape[bar], Math.Abs((int)BitConverter.ToInt16(bytes, (int)i * 2)) / 32768f);
        }
        return shape;
    }

    /// <summary>Start and length of each piece: 8 to 14.5 seconds, ending in the quietest third of a second there.</summary>
    public static List<int[]> Cut(short[] sound)
    {
        const int step = Rate / 50, pause = 16 * step, longest = Rate * 29 / 2;
        var list = new List<int[]>();
        int start = 0;
        while (sound.Length - start > longest)
        {
            int best = 0;
            long quietest = long.MaxValue;
            for (int at = start + Rate * 8; at <= start + longest - pause; at += step)
            {
                long sum = 0;
                for (int i = at; i < at + pause; i++) sum += Math.Abs((int)sound[i]);
                if (sum < quietest) { quietest = sum; best = at + pause / 2; }
            }
            list.Add(new[] { start, best - start });
            start = best;
        }
        if (sound.Length > start) list.Add(new[] { start, sound.Length - start });
        return list;
    }

    async Task<string> Write(string language)
    {
        if (cancelled) return null;
        // Steps of a tenth of a second fit the pieces exactly, so the model gets one whole piece at a time.
        string filter = "asetnsamples=n=" + Rate / 10 + ",whisper=model=" + Path.GetFileName(Model) + ":language=" + language + ":destination=-:format=text:queue=" + PieceSeconds;
        string[] result = await Run("-v error -progress pipe:2 -i \"" + pieces + "\" -af " + filter + " -f null -");
        writer.WaitForExit();
        if (!cancelled && writer.ExitCode != 0) throw new InvalidOperationException("The speech could not be read.\n" + result[1]);
        var lines = result[0].Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
        if (lines.Count > 0 && lines.Last() == "you") lines.RemoveAt(lines.Count - 1); // what the model writes for a silent ending
        return string.Join(" ", lines);
    }

    void Kill()
    {
        try { if (writer != null && !writer.HasExited) writer.Kill(); }
        catch (Exception) { } // it ended by itself in the meantime
    }

    public void Cancel() { cancelled = stop = true; Kill(); }

    /// <summary>Drops everything, for when the app exits.</summary>
    public void Drop()
    {
        Cancel();
        try { recording.Wait(2000); if (writer != null) writer.WaitForExit(2000); DeleteFiles(); }
        catch (Exception) { } // exiting anyway; Windows clears its temp folder
    }
}

/// <summary>A frozen picture of the screen on which the user drags a box, so moving video holds still.</summary>
class Picker : Forms.Form
{
    readonly Drawing.Bitmap screen, dimmed;
    Drawing.Point start;
    Drawing.Rectangle box;
    bool dragging;

    /// <summary>The chosen part of the screen, or null if cancelled.</summary>
    public static Drawing.Bitmap Pick()
    {
        using (var p = new Picker())
            return p.ShowDialog() == Forms.DialogResult.OK ? p.screen.Clone(p.box, p.screen.PixelFormat) : null;
    }

    Picker()
    {
        // shortcut: system-DPI aware, so monitors with different scaling are read slightly blurred; add a per-monitor manifest if that matters
        var area = Forms.SystemInformation.VirtualScreen;
        screen = new Drawing.Bitmap(area.Width, area.Height, Drawing.Imaging.PixelFormat.Format32bppRgb);
        using (var g = Drawing.Graphics.FromImage(screen)) g.CopyFromScreen(area.Location, Drawing.Point.Empty, area.Size);
        dimmed = new Drawing.Bitmap(screen);
        using (var g = Drawing.Graphics.FromImage(dimmed))
        using (var shade = new Drawing.SolidBrush(Drawing.Color.FromArgb(115, 0, 0, 0))) g.FillRectangle(shade, 0, 0, area.Width, area.Height);

        AutoScaleMode = Forms.AutoScaleMode.None;
        FormBorderStyle = Forms.FormBorderStyle.None;
        StartPosition = Forms.FormStartPosition.Manual;
        Bounds = area;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        KeyPreview = true;
        Cursor = Forms.Cursors.Cross;
        Text = "Select text";
    }

    protected override void OnShown(EventArgs e) { base.OnShown(e); Activate(); }
    protected override void OnPaintBackground(Forms.PaintEventArgs e) { }
    protected override void OnPaint(Forms.PaintEventArgs e)
    {
        e.Graphics.DrawImage(dimmed, e.ClipRectangle, e.ClipRectangle, Drawing.GraphicsUnit.Pixel);
        if (box.Width > 0 && box.Height > 0)
        {
            e.Graphics.DrawImage(screen, box, box, Drawing.GraphicsUnit.Pixel);
            using (var pen = new Drawing.Pen(Drawing.Color.FromArgb(244, 185, 62), 3)) e.Graphics.DrawRectangle(pen, box);
        }
        else DrawHint(e.Graphics);
    }

    void DrawHint(Drawing.Graphics g)
    {
        const string hint = "Drag a box around the text      Esc to cancel";
        var main = Forms.Screen.PrimaryScreen.Bounds;
        main.Offset(-Left, -Top);
        using (var font = new Drawing.Font("Segoe UI Semibold", 12))
        using (var back = new Drawing.SolidBrush(Drawing.Color.FromArgb(14, 23, 25)))
        {
            var size = g.MeasureString(hint, font);
            var pill = new Drawing.RectangleF(main.X + (main.Width - size.Width) / 2 - 24, main.Y + 48, size.Width + 48, size.Height + 24);
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var path = new Drawing.Drawing2D.GraphicsPath())
            {
                path.AddArc(pill.X, pill.Y, pill.Height, pill.Height, 90, 180);
                path.AddArc(pill.Right - pill.Height, pill.Y, pill.Height, pill.Height, 270, 180);
                path.CloseFigure();
                g.FillPath(back, path);
            }
            g.DrawString(hint, font, Drawing.Brushes.White, pill.X + 24, pill.Y + 12);
        }
    }

    protected override void OnMouseDown(Forms.MouseEventArgs e)
    {
        if (e.Button != Forms.MouseButtons.Left) { DialogResult = Forms.DialogResult.Cancel; return; }
        start = e.Location;
        dragging = true;
        Invalidate();
    }
    protected override void OnMouseMove(Forms.MouseEventArgs e)
    {
        if (!dragging) return;
        var old = box;
        box = Drawing.Rectangle.Intersect(ClientRectangle, Drawing.Rectangle.FromLTRB(Math.Min(start.X, e.X), Math.Min(start.Y, e.Y), Math.Max(start.X, e.X), Math.Max(start.Y, e.Y)));
        var dirty = old.IsEmpty ? ClientRectangle : Drawing.Rectangle.Union(old, box);
        dirty.Inflate(4, 4);
        Invalidate(dirty);
    }
    protected override void OnMouseUp(Forms.MouseEventArgs e)
    {
        if (!dragging) return;
        dragging = false;
        if (box.Width > 8 && box.Height > 8) DialogResult = Forms.DialogResult.OK;
        else { box = Drawing.Rectangle.Empty; Invalidate(); }
    }
    protected override void OnKeyDown(Forms.KeyEventArgs e) { if (e.KeyCode == Forms.Keys.Escape) DialogResult = Forms.DialogResult.Cancel; }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { screen.Dispose(); dimmed.Dispose(); }
        base.Dispose(disposing);
    }
}

/// <summary>The sound as bars: live while listening, and then filling with colour as it is written.</summary>
class Wave : FrameworkElement
{
    public const int Bars = 52;
    readonly float[] shown = new float[Bars];
    public float[] Heights = new float[Bars];
    public double Filled; // 0 to 1
    public Brush Colour = Brushes.Gray;
    static readonly Brush Rest = new SolidColorBrush(Color.FromRgb(58, 76, 80));

    public void Add(float level) { Array.Copy(Heights, 1, Heights, 0, Bars - 1); Heights[Bars - 1] = level; Array.Copy(Heights, shown, Bars); InvalidateVisual(); }

    /// <summary>Moves the bars a little closer to their heights. False once they are there.</summary>
    public bool Step()
    {
        bool moving = false;
        for (int i = 0; i < Bars; i++)
        {
            float d = Heights[i] - shown[i];
            if (Math.Abs(d) > 0.004) moving = true;
            shown[i] += SystemParameters.ClientAreaAnimation ? d * 0.25f : d;
        }
        InvalidateVisual();
        return moving;
    }

    protected override void OnRender(DrawingContext g)
    {
        double step = ActualWidth / Bars, width = Math.Max(2, step * 0.56);
        for (int i = 0; i < Bars; i++)
        {
            double height = Math.Max(width, Math.Min(1, Math.Pow(shown[i], 0.7)) * ActualHeight);
            g.DrawRoundedRectangle((i + 0.5) / Bars <= Filled ? Colour : Rest, null, new Rect(i * step + (step - width) / 2, (ActualHeight - height) / 2, width, height), width / 2, width / 2);
        }
    }
}

/// <summary>One copied text in the list.</summary>
class Entry : INotifyPropertyChanged
{
    string text;
    readonly string about;
    public event PropertyChangedEventHandler PropertyChanged;
    public Entry(string from, string text, string file) { From = from; this.text = text; about = DateTime.Now.ToShortTimeString() + (file == null ? "" : ",  " + file); }
    public string From { get; private set; }
    public string About { get { int n = Regex.Matches(text, @"\S+").Count; return n + (n == 1 ? " word,  " : " words,  ") + about; } }
    public string Text
    {
        get { return text; }
        set
        {
            text = value;
            if (PropertyChanged == null) return;
            PropertyChanged(this, new PropertyChangedEventArgs("Text"));
            PropertyChanged(this, new PropertyChangedEventArgs("About"));
        }
    }
}

class App
{
    const string HotkeyText = "Ctrl + Alt + X";
    const string SpeechText = "Ctrl + Alt + S";
    public static readonly string Folder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
    const string ShowSignal = "Alfaaz.Show";
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    readonly Window win;
    readonly Forms.NotifyIcon tray = new Forms.NotifyIcon();
    Window toast;
    string speechHint = SpeechText;
    bool busy, exiting;
    Speech speech;
    bool writing;
    string hindi, shown; // the last speech as heard and as put in the window
    Entry spoken; // its place in the list
    readonly ObservableCollection<Entry> items = new ObservableCollection<Entry>(); // newest first
    List<Entry> removed; // for Undo
    readonly Wave wave = new Wave();
    readonly DispatcherTimer frame = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr window, int index, int value);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    readonly bool canHear = File.Exists(Speech.Model) && File.Exists(Speech.Program); // the small package has no speech files
    const string Settings = @"HKEY_CURRENT_USER\Software\Alfaaz";
    readonly DispatcherTimer clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

    T Get<T>(string name) where T : class { return (T)win.FindName(name); }

    App()
    {
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Window.xaml"))
            win = (Window)XamlReader.Load(s);
        Get<Border>("WaveHost").Child = wave;
        Rest();
        Get<Button>("Grab").Click += delegate { Grab(); };
        Get<Button>("Listen").Click += delegate { if (writing) speech.Cancel(); else Listen(); };
        Get<Button>("Choose").Click += delegate { Choose(); };
        Get<RadioButton>(Equals(Registry.GetValue(Settings, "Script", null), "Hindi") ? "InHindi" : "InRoman").IsChecked = true;
        Get<RadioButton>("InRoman").Checked += delegate { ScriptChanged(); };
        Get<RadioButton>("InHindi").Checked += delegate { ScriptChanged(); };
        if (!canHear)
        {
            Get<FrameworkElement>("Hearing").Visibility = Get<FrameworkElement>("Stage").Visibility = Visibility.Collapsed;
            DockPanel.SetDock(Get<StackPanel>("Actions"), Dock.Top);
            Get<TextBlock>("About").Text = "Play a video, on YouTube or this PC. Then drag a box around the text you see. Each copy is kept here.";
        }
        Get<Button>("HideWindow").Click += delegate { win.Close(); };
        Get<Button>("Minimize").Click += delegate { win.WindowState = WindowState.Minimized; };
        Get<Button>("Clear").Click += delegate { removed = items.ToList(); items.Clear(); ItemsChanged(removed.Count == 1 ? "1 text removed" : removed.Count + " texts removed"); };
        Get<Button>("Undo").Click += delegate { var back = removed; items.Clear(); foreach (var e in back) items.Add(e); ItemsChanged(); };
        Get<Button>("CopyAll").Click += delegate { Get<TextBlock>("Status").Text = Copied(string.Join("\r\n\r\n", items.Reverse().Select(e => e.Text.Trim()))); };
        Get<ItemsControl>("Items").ItemsSource = items;
        Get<ItemsControl>("Items").AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
        {
            var button = (Button)e.OriginalSource;
            var entry = (Entry)button.DataContext;
            if (Equals(button.Tag, "Copy")) { Get<TextBlock>("Status").Text = Copied(entry.Text); return; }
            var before = items.ToList();
            items.Remove(entry);
            removed = before;
            ItemsChanged("1 text removed");
        }));
        ItemsChanged();
        if (canHear)
        {
            win.AllowDrop = true;
            win.PreviewDragOver += (s, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = speech == null ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; } };
            win.PreviewDrop += (s, e) => { var files = e.Data.GetData(DataFormats.FileDrop) as string[]; if (files != null) { e.Handled = true; WriteFile(files[0]); } };
        }

        try { Reader.Start(); } // warm up now, so the first copy is quick
        catch (Exception ex) { MessageBox.Show(ex.Message, "Alfaaz", MessageBoxButton.OK, MessageBoxImage.Warning); }

        var icon = Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
        tray.Icon = icon;
        tray.Text = "Alfaaz (" + HotkeyText + ")";
        tray.ContextMenu = new Forms.ContextMenu(new[] {
            new Forms.MenuItem("Select text on screen", delegate { Grab(); }),
            new Forms.MenuItem("Start or stop copying speech", delegate { Listen(); }) { Visible = canHear },
            new Forms.MenuItem("Open", delegate { Show(); }),
            new Forms.MenuItem("Exit", delegate { exiting = true; win.Close(); }) });
        tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) Show(); };
        tray.Visible = true;

        // Closing only hides the window, so the shortcut keeps working while a video plays.
        bool told = false;
        win.Closing += (s, e) =>
        {
            if (exiting) return;
            e.Cancel = true;
            win.Hide();
            if (!told) tray.ShowBalloonTip(4000, "Still running", "Press " + HotkeyText + " to copy text from a video. Right-click this icon to exit.", Forms.ToolTipIcon.None);
            told = true;
        };
        win.Closed += delegate { if (speech != null) speech.Drop(); Reader.Stop(); tray.Dispose(); Application.Current.Shutdown(); };

        IntPtr handle = new WindowInteropHelper(win).EnsureHandle();
        HwndSource.FromHwnd(handle).AddHook(OnMessage);
        ApplyTheme();
        SetWindowLong(handle, -16, GetWindowLong(handle, -16) & ~0x80000 /* system menu: its buttons would shine through the glass */);
        bool registered = RegisterHotKey(handle, 1, 0x4003 /* Ctrl, Alt, no repeat */, 'X');
        Get<TextBlock>("Shortcut").Text = registered ? HotkeyText : HotkeyText + " is used by another app";
        if (canHear && !RegisterHotKey(handle, 2, 0x4003, 'S')) speechHint = SpeechText + " is used by another app";
        Get<TextBlock>("ListenHint").Text = speechHint;
    }

    IntPtr OnMessage(IntPtr window, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        if (message == 0x0312 /* WM_HOTKEY */) { handled = true; win.Dispatcher.BeginInvoke(w.ToInt32() == 2 ? new Action(Listen) : Grab); }
        else if (message == 0x001A /* WM_SETTINGCHANGE */ && l != IntPtr.Zero && Marshal.PtrToStringUni(l) == "ImmersiveColorSet") ApplyTheme();
        return IntPtr.Zero;
    }

    /// <summary>Without a message the list grew or came back, so there is nothing left to undo.</summary>
    void ItemsChanged(string message = null)
    {
        if (message == null) removed = null;
        Get<FrameworkElement>("Empty").Visibility = items.Count > 0 ? Visibility.Hidden : Visibility.Visible;
        Get<Button>("CopyAll").IsEnabled = Get<Button>("Clear").IsEnabled = items.Count > 0;
        Get<Button>("Undo").Visibility = removed == null ? Visibility.Collapsed : Visibility.Visible;
        Get<TextBlock>("Status").Text = message ?? (items.Count == 0 ? "" : items.Count == 1 ? "1 text" : items.Count + " texts, newest first");
    }

    static string Copied(string text) { return Copy(text) ? "Copied. Paste with Ctrl + V" : "Clipboard is busy, try again"; }

    void Show()
    {
        win.Show();
        win.WindowState = WindowState.Normal;
        win.Activate();
    }

    async void Grab()
    {
        if (busy) return;
        busy = true;
        bool wasVisible = win.IsVisible && win.WindowState == WindowState.Normal;
        try
        {
            // Our own windows must be off the screen before it is photographed.
            if (toast != null) toast.Close();
            if (wasVisible) { win.Hide(); await Task.Delay(250); }
            string text;
            using (var picture = Picker.Pick())
            {
                if (picture == null) return;
                text = (await Reader.Read(picture)).Trim();
            }
            if (text == "") { Toast("No text found", "Pause on a clear frame and draw the box a little bigger.", "Screen"); return; }
            Keep("Screen", text, null);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Alfaaz", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally
        {
            busy = false;
            if (wasVisible) { win.ShowActivated = false; win.Show(); win.ShowActivated = true; }
        }
    }

    Entry Keep(string from, string text, string file)
    {
        var entry = new Entry(from, text, file);
        items.Insert(0, entry);
        ItemsChanged();
        // Even if the clipboard is taken, the text is safe in the window.
        Toast(Copy(text) ? "Copied" : "Clipboard is busy. Click here for the text", text, from);
        return entry;
    }

    /// <summary>First call starts listening to what the PC plays, the next one stops and copies the words.</summary>
    async void Listen()
    {
        if (writing) return;
        if (speech != null) { await Write("Start copying speech while the video is playing.", null); return; }
        speech = new Speech();
        wave.Heights = new float[Wave.Bars];
        ShowClock("Listening", "Stop and copy", speechHint, "FromSound");
        int quiet = 0;
        Animate(delegate
        {
            wave.Add(speech.Level);
            quiet = speech.Level < 0.001 ? quiet + 1 : 0;
            Get<TextBlock>("StageHint").Text = quiet > 75 ? "No sound right now. Is the video playing?" : "Hearing everything this PC plays";
        });
        Toast("Listening to the video", "Press " + SpeechText + " again to stop and copy the words.", "Speech");
    }

    void Choose()
    {
        var pick = new OpenFileDialog { Title = "Choose a video", Filter = "Video and sound|*.mp4;*.mov;*.mkv;*.webm;*.avi;*.m4v;*.wmv;*.3gp;*.ts;*.mp3;*.m4a;*.wav;*.aac;*.ogg;*.opus;*.flac|All files|*.*" };
        if (pick.ShowDialog(win) == true) WriteFile(pick.FileName);
    }

    async void WriteFile(string file)
    {
        if (speech != null) return; // the shortcut may have started listening meanwhile
        speech = new Speech(file);
        await Write("No words were found in this video.", Path.GetFileName(file));
    }

    void Animate(Action step)
    {
        if (frame.Tag != null) frame.Tick -= (EventHandler)frame.Tag;
        EventHandler tick = delegate { step(); };
        frame.Tag = tick;
        frame.Tick += tick;
        frame.Start();
    }

    void ShowClock(string doing, string button, string hint, string colour)
    {
        var since = Stopwatch.StartNew();
        if (clock.Tag != null) clock.Tick -= (EventHandler)clock.Tag;
        EventHandler tick = delegate { Get<TextBlock>("Time").Text = since.Elapsed.ToString(since.Elapsed.TotalHours < 1 ? "m\\:ss" : "h\\:mm\\:ss"); };
        clock.Tag = tick;
        clock.Tick += tick;
        clock.Start();
        tick(null, null);
        Get<TextBlock>("State").Text = doing;
        Get<TextBlock>("ListenTitle").Text = button;
        Get<TextBlock>("ListenHint").Text = hint;
        Get<TextBlock>("ListenIcon").Text = doing == "Listening" ? "\uE71A" : "\uE711";
        Get<System.Windows.Shapes.Shape>("Dot").Fill = wave.Colour = (Brush)win.Resources[colour];
        wave.Filled = doing == "Listening" ? 1 : 0;
        Get<Button>("Choose").IsEnabled = false;
    }

    /// <summary>The panel when nothing is going on: a still, low wave.</summary>
    void Rest()
    {
        clock.Stop();
        Get<TextBlock>("State").Text = "Ready";
        Get<TextBlock>("Time").Text = "";
        Get<TextBlock>("StageHint").Text = "The sound of your video shows up here";
        Get<TextBlock>("ListenTitle").Text = "Copy speech";
        Get<TextBlock>("ListenHint").Text = speechHint;
        Get<TextBlock>("ListenIcon").Text = "\uE767";
        Get<System.Windows.Shapes.Shape>("Dot").Fill = new SolidColorBrush(Color.FromRgb(94, 114, 118));
        Get<Button>("Choose").IsEnabled = true;
        wave.Filled = 0;
        wave.Heights = Enumerable.Range(0, Wave.Bars).Select(i => (float)(0.05 + 0.16 * Math.Pow(Math.Sin(i * 0.33) * Math.Sin(i * 0.121 + 0.4), 2))).ToArray();
        Animate(delegate { if (!wave.Step()) frame.Stop(); });
    }

    async Task Write(string ifEmpty, string file)
    {
        writing = true;
        ShowClock("Writing", "Cancel", "Nothing will be copied", file == null ? "FromSound" : "FromFile");
        string what = file ?? "What was just played";
        Animate(delegate
        {
            if (speech.Shape != null) wave.Heights = speech.Shape;
            wave.Filled += (speech.Progress - wave.Filled) * 0.12;
            wave.Step();
            Get<TextBlock>("StageHint").Text = (speech.Shape == null ? "Getting the sound: " : (int)Math.Round(speech.Progress * 100) + "% written: ") + what;
        });
        try
        {
            string text = await speech.Finish();
            if (exiting || text == null) return;
            if (text == "") { Toast("No speech heard", ifEmpty, "Speech"); return; }
            hindi = text;
            shown = await InScript(text);
            spoken = Keep(file == null ? "Speech" : "File", shown, file);
        }
        catch (Exception ex) { if (!exiting) MessageBox.Show(ex.Message, "Alfaaz", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally
        {
            speech = null;
            writing = false;
            Rest();
        }
    }

    Task<string> InScript(string text) { return Get<RadioButton>("InRoman").IsChecked == true ? Reader.Roman(text) : Task.FromResult(text); }

    /// <summary>Remembers the choice and rewrites the last speech in it. Older text stays as it is.</summary>
    async void ScriptChanged()
    {
        try
        {
            Registry.SetValue(Settings, "Script", Get<RadioButton>("InHindi").IsChecked == true ? "Hindi" : "Roman");
            if (hindi == null) return;
            string text = await InScript(hindi);
            if (!items.Contains(spoken) || spoken.Text != shown || text == shown) return; // removed or edited by hand
            spoken.Text = shown = text;
            Get<TextBlock>("Status").Text = Copied(text);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Alfaaz", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    static bool Copy(string text)
    {
        try { Forms.Clipboard.SetDataObject(text, true, 10, 60); return true; }
        catch (ExternalException) { return false; }
    }

    void Toast(string title, string body, string from)
    {
        var words = new StackPanel { Margin = new Thickness(14, 12, 18, 14) };
        var inside = new DockPanel();
        inside.Children.Add(new Border { Width = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(12, 14, 0, 14), Background = (Brush)win.Resources[from == "Screen" ? "FromScreen" : from == "File" ? "FromFile" : "FromSound"] });
        inside.Children.Add(words);
        words.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14 });
        words.Children.Add(new TextBlock { Text = body, Opacity = 0.8, TextWrapping = TextWrapping.Wrap, MaxHeight = 74, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 0) });
        var t = new Window
        {
            Title = "Alfaaz", WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ShowActivated = false,
            ShowInTaskbar = false, Topmost = true, Width = 400, SizeToContent = SizeToContent.Height, FontFamily = win.FontFamily, FontSize = 13, Cursor = System.Windows.Input.Cursors.Hand,
            Content = new Border { CornerRadius = new CornerRadius(14), Background = new SolidColorBrush(Color.FromRgb(14, 23, 25)), BorderBrush = new SolidColorBrush(Color.FromRgb(46, 62, 66)), BorderThickness = new Thickness(1), Child = inside }
        };
        t.Foreground = Brushes.White;
        t.Loaded += delegate
        {
            t.Left = SystemParameters.WorkArea.Left + (SystemParameters.WorkArea.Width - t.ActualWidth) / 2;
            t.Top = SystemParameters.WorkArea.Bottom - t.ActualHeight - 40;
        };
        t.MouseLeftButtonUp += delegate { t.Close(); Show(); };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += delegate { t.Close(); };
        t.Closed += delegate { timer.Stop(); if (toast == t) toast = null; };
        toast = t;
        t.Show();
        timer.Start();
    }

    void ApplyTheme()
    {
        int dark = Equals(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1), 0) ? 1 : 0;
        // Frosted glass behind the window from Windows 11 22H2 on; older ones refuse and get a solid colour.
        IntPtr handle = new WindowInteropHelper(win).Handle;
        int acrylic = 3;
        DwmSetWindowAttribute(handle, 20 /* dark frame */, ref dark, 4);
        bool glass = DwmSetWindowAttribute(handle, 38 /* backdrop */, ref acrylic, 4) == 0 && !SystemParameters.HighContrast;
        win.Background = Brushes.Transparent;
        HwndSource.FromHwnd(handle).CompositionTarget.BackgroundColor = glass ? Colors.Transparent : Colors.Black;
        string[] names = { "Bg", "Side", "Card", "Stroke", "Hover", "Text", "Muted", "FromScreen", "FromSound", "FromFile" };
        string[] colours = dark == 1
            ? new[] { "#D9152023", "#66090F11", "#E61D2A2E", "#33B9D3D8", "#14FFFFFF", "#F1F6F6", "#A3B4B6", "#F4B93E", "#FF7A6B", "#5DB9F0" }
            : new[] { "#D9E9EFF0", "#80FFFFFF", "#F2FFFFFF", "#2E17353B", "#0F0E1719", "#0E1719", "#4C6065", "#F4B93E", "#FF7A6B", "#5DB9F0" };
        for (int i = 0; i < names.Length; i++)
        {
            var colour = (Color)ColorConverter.ConvertFromString(colours[i]);
            if (!glass && names[i] == "Bg") colour.A = 255;
            win.Resources[names[i]] = new SolidColorBrush(colour);
        }
    }

    static string SelfTest()
    {
        string[] expected = { "Subscribe karo 25 videos", "\u0928\u092E\u0938\u094D\u0924\u0947 \u0926\u094B\u0938\u094D\u0924\u094B" };
        using (var b = new Drawing.Bitmap(700, 200))
        {
            using (var g = Drawing.Graphics.FromImage(b))
            using (var f = new Drawing.Font("Nirmala UI", 28))
            {
                g.Clear(Drawing.Color.FromArgb(40, 60, 90));
                for (int i = 0; i < 2; i++) Forms.TextRenderer.DrawText(g, expected[i], f, new Drawing.Point(20, 20 + 80 * i), Drawing.Color.White);
            }
            string text = Task.Run(() => Reader.Read(b)).Result;
            string roman = Task.Run(() => Reader.Roman(expected[1])).Result;
            Reader.Stop();
            if (roman != "Namaste doston" && roman != "Namaste dosto") return "Roman: " + roman;
            if (text != string.Join(Environment.NewLine, expected)) return "Read as: " + text;
        }
        // 34 seconds of noise with silence at 12 s and 23 s: the cuts must land there.
        var sound = new short[34 * 16000];
        for (int i = 0; i < sound.Length; i++) sound[i] = (short)(i % 2 == 0 ? 900 : -900);
        Array.Clear(sound, 12 * 16000, 8000);
        Array.Clear(sound, 23 * 16000, 8000);
        var cuts = Speech.Cut(sound);
        if (cuts.Count != 3 || cuts[1][0] / 16000 != 12 || cuts[2][0] / 16000 != 23 || cuts.Sum(c => c[1]) != sound.Length) return "Cuts: " + string.Join(" ", cuts.Select(c => c[0] / 16000.0));

        if (!File.Exists(Speech.Model)) return null; // small package
        string wav = Path.Combine(Path.GetTempPath(), "alfaaz-" + Process.GetCurrentProcess().Id + ".wav");
        using (var voice = new System.Speech.Synthesis.SpeechSynthesizer())
        {
            voice.SetOutputToWaveFile(wav);
            voice.Speak("Hello friends, today we will learn how to edit videos faster.");
        }
        string heard = Task.Run(() => new Speech(wav).Finish()).Result;
        if (!File.Exists(wav)) return "A chosen file was deleted";
        File.Delete(wav);
        return heard.Contains("learn how to edit videos faster") ? null : "Heard: " + heard;
    }

    [STAThread]
    static int Main(string[] args)
    {
        // Developer switch, used by build.ps1.
        if (args.Length == 1 && args[0] == "--selftest")
        {
            string error = SelfTest();
            if (error != null) Console.Error.WriteLine(error);
            return error == null ? 0 : 1;
        }

        bool first;
        using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignal, out first))
        {
            if (!first) { signal.Set(); return 0; } // already running: ask that one to show itself
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var app = new App();
            ThreadPool.RegisterWaitForSingleObject(signal, delegate { application.Dispatcher.BeginInvoke(new Action(app.Show)); }, null, -1, false);
            app.Show();
            application.Run();
        }
        return 0;
    }
}
