using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

internal static partial class NodeWatchAgentNative
{
    private static void ConfigureDpi()
    {
        try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; }
        catch (EntryPointNotFoundException) { }
        SetProcessDPIAware();
    }

    private static void StopSupervisor()
    {
        string name = Environment.GetEnvironmentVariable("NODEWATCH_STOP_EVENT");
        if (!String.IsNullOrEmpty(name))
        {
            using (var signal = EventWaitHandle.OpenExisting(name))
                signal.Set();
        }
        WriteLog("Агент остановлен по команде сайта.");
    }

    private static void Power(string command)
    {
        try
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                command == "reboot" ? "/r /t 5" : "/s /t 5") { UseShellExecute = false, CreateNoWindow = true };
            using (var process = Process.Start(info)) { }
            WriteLog("Команда питания: " + command);
        }
        catch (Win32Exception e) { WriteLog("Не удалось выполнить команду питания: " + e.Message); }
    }

    private static void ReadGpu(Dictionary<string, object> packet)
    {
        try
        {
            var info = new ProcessStartInfo("nvidia-smi.exe",
                "--query-gpu=utilization.gpu,memory.used,memory.total --format=csv,noheader,nounits")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using (var process = Process.Start(info))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(2000)) { process.Kill(); return; }
                if (process.ExitCode != 0) return;
                var values = output.GetAwaiter().GetResult().Split('\n')[0].Split(',');
                double utilization, used, total;
                if (values.Length == 3 && ParseNumber(values[0], out utilization) &&
                    ParseNumber(values[1], out used) && ParseNumber(values[2], out total) && total > 0)
                {
                    packet["gpu"] = utilization;
                    packet["gpu_mem"] = Math.Round(100 * used / total, 1);
                }
            }
        }
        catch (Win32Exception) { }
        catch (InvalidOperationException) { }
        catch (IOException) { }
    }

    private static bool ParseNumber(string value, out double number)
    {
        return Double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
            !Double.IsNaN(number) && !Double.IsInfinity(number);
    }

    private static string TextValue(Dictionary<string, object> data, string key)
    {
        object value;
        return data.TryGetValue(key, out value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : "";
    }

    private static void ShowMaterial(Dictionary<string, object> material)
    {
        try
        {
            string type = TextValue(material, "type");
            if (type == "url")
            {
                string text = TextValue(material, "url");
                Uri url;
                if (text.Length > 2048 || Array.Exists(text.ToCharArray(), Char.IsWhiteSpace) ||
                    !Uri.TryCreate(text, UriKind.Absolute, out url) || (url.Scheme != "http" && url.Scheme != "https") ||
                    String.IsNullOrEmpty(url.Host) || !String.IsNullOrEmpty(url.UserInfo))
                    throw new InvalidDataException("Недопустимая ссылка.");
                using (var process = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })) { }
            }
            else if (type == "photo")
            {
                string encoded = TextValue(material, "image");
                if (encoded.Length > 2666668) throw new InvalidDataException("Фото слишком большое.");
                byte[] bytes = Convert.FromBase64String(encoded);
                if (bytes.Length == 0 || bytes.Length > 2000000) throw new InvalidDataException("Недопустимый размер фото.");
                using (var input = new MemoryStream(bytes))
                using (var image = Image.FromStream(input, false, true))
                {
                    if ((!image.RawFormat.Equals(ImageFormat.Jpeg) && !image.RawFormat.Equals(ImageFormat.Png)) ||
                        (long)image.Width * image.Height > 20000000)
                        throw new InvalidDataException("Недопустимый формат или размер фото.");
                    string folder = Path.Combine(Path.GetTempPath(), "nodewatch_photos");
                    Directory.CreateDirectory(folder);
                    foreach (string old in Directory.GetFiles(folder, "*.png"))
                    {
                        try { if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-1)) File.Delete(old); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".png");
                    image.Save(path, ImageFormat.Png);
                    using (var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { }
                }
            }
            else return;
            WriteLog("Открыт материал: " + type);
        }
        catch (Exception error) { WriteLog("Не удалось открыть материал: " + error.GetType().Name); }
    }

    private static void ScreenLoop(string host, string name, string token)
    {
        int delay = 1;
        while (true)
        {
            var duration = Stopwatch.StartNew();
            try { StreamScreen(host, name, token); }
            catch (Exception error) { WriteLog("Канал экрана прерван: " + error.GetType().Name); }
            if (duration.Elapsed.TotalSeconds > 60) delay = 1;
            Thread.Sleep(delay * 1000);
            delay = Math.Min(delay * 2, 30);
        }
    }

    private sealed class ScreenSession
    {
        public volatile bool Viewing;
        public volatile bool Closed;
        private readonly object boundsLock = new object();
        private Rectangle bounds;
        public Rectangle Bounds
        {
            get { lock (boundsLock) return bounds; }
            set { lock (boundsLock) bounds = value; }
        }
    }

    private static void StreamScreen(string host, string name, string token)
    {
        using (var client = new TcpClient())
        {
            if (!client.ConnectAsync(host, Port).Wait(5000)) throw new IOException("Истекло время подключения.");
            client.SendTimeout = 10000;
            var stream = client.GetStream();
            var json = new System.Web.Script.Serialization.JavaScriptSerializer();
            WriteLine(stream, json.Serialize(new { type = "screen", name = name, token = token }));
            var session = new ScreenSession();
            var commands = new Thread(() => ReadScreenCommands(stream, session)) { IsBackground = true };
            commands.Start();
            try
            {
                var ping = Stopwatch.StartNew();
                while (!session.Closed)
                {
                    if (!Paused && session.Viewing)
                    {
                        var elapsed = Stopwatch.StartNew();
                        var bounds = Screen.PrimaryScreen.Bounds;
                        var jpeg = Capture(bounds);
                        if (Paused || !session.Viewing || session.Closed) continue;
                        session.Bounds = bounds;
                        WriteLine(stream, json.Serialize(new { type = "frame", size = jpeg.Length }));
                        stream.Write(jpeg, 0, jpeg.Length);
                        Thread.Sleep((int)Math.Max(0, 1000.0 / 15 - elapsed.ElapsedMilliseconds));
                    }
                    else
                    {
                        if (Paused) session.Viewing = false;
                        if (ping.ElapsedMilliseconds >= 10000)
                        {
                            WriteLine(stream, "{\"type\":\"ping\"}");
                            ping.Restart();
                        }
                        Thread.Sleep(50);
                    }
                }
            }
            finally
            {
                client.Close();
                commands.Join(1000);
            }
        }
    }

    private static void WriteLine(NetworkStream stream, string line)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void ReadScreenCommands(NetworkStream stream, ScreenSession session)
    {
        try
        {
            var json = new System.Web.Script.Serialization.JavaScriptSerializer();
            using (var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var data = json.Deserialize<Dictionary<string, object>>(line);
                    string command = TextValue(data, "cmd");
                    if (command == "start") session.Viewing = !Paused;
                    else if (command == "stop") session.Viewing = false;
                    else if (session.Viewing && !Paused && !session.Bounds.IsEmpty)
                    {
                        if (command == "mouse") ApplyMouse(data, session.Bounds);
                        else if (command == "key") ApplyKey(data);
                    }
                }
            }
        }
        catch (Exception error) { WriteLog("Чтение команд экрана завершилось: " + error.GetType().Name); }
        finally { session.Closed = true; }
    }

    private static readonly ImageCodecInfo Jpeg = Array.Find(ImageCodecInfo.GetImageEncoders(), codec => codec.FormatID == ImageFormat.Jpeg.Guid);

    private static byte[] Capture(Rectangle bounds)
    {
        int width = Math.Min(bounds.Width, 1920);
        int height = Math.Max(1, bounds.Height * width / bounds.Width);
        using (var source = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb))
        using (var frame = new Bitmap(width, height, PixelFormat.Format24bppRgb))
        {
            using (var capture = Graphics.FromImage(source)) capture.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
            using (var graphics = Graphics.FromImage(frame))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                graphics.DrawImage(source, new Rectangle(0, 0, width, height));
                var cursor = Cursor.Position;
                if (bounds.Contains(cursor))
                {
                    int x = (cursor.X - bounds.Left) * width / bounds.Width;
                    int y = (cursor.Y - bounds.Top) * height / bounds.Height;
                    var arrow = new[] { new Point(x,y), new Point(x,y+19), new Point(x+5,y+15),
                        new Point(x+8,y+22), new Point(x+12,y+20), new Point(x+8,y+13), new Point(x+16,y+13) };
                    graphics.FillPolygon(Brushes.White, arrow);
                    graphics.DrawPolygon(Pens.Black, arrow);
                }
            }
            using (var output = new MemoryStream())
            using (var settings = new EncoderParameters(1))
            {
                settings.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
                frame.Save(output, Jpeg, settings);
                return output.ToArray();
            }
        }
    }

    private static void ApplyMouse(Dictionary<string, object> data, Rectangle bounds)
    {
        double x, y;
        if (Paused || !ParseNumber(TextValue(data, "x"), out x) || !ParseNumber(TextValue(data, "y"), out y) ||
            x < 0 || x > 1 || y < 0 || y > 1) return;
        string kind = TextValue(data, "type");
        if (kind != "move" && kind != "click" && kind != "scroll") return;
        Cursor.Position = new Point(bounds.Left + (int)Math.Round(x * (bounds.Width - 1)),
            bounds.Top + (int)Math.Round(y * (bounds.Height - 1)));
        if (kind == "click")
        {
            string button = TextValue(data, "button");
            uint down = button == "right" ? 8u : button == "middle" ? 32u : 2u;
            mouse_event(down, 0, 0, 0, UIntPtr.Zero);
            mouse_event(down * 2, 0, 0, 0, UIntPtr.Zero);
        }
        else if (kind == "scroll")
        {
            int delta;
            if (Int32.TryParse(TextValue(data, "dy"), out delta))
                mouse_event(0x800, 0, 0, unchecked((uint)(Math.Max(-20, Math.Min(20, delta)) * 120)), UIntPtr.Zero);
        }
    }

    private static readonly Dictionary<string, Keys> NamedKeys = new Dictionary<string, Keys> {
        {"Enter",Keys.Enter}, {"Backspace",Keys.Back}, {"Tab",Keys.Tab}, {"Escape",Keys.Escape},
        {"Delete",Keys.Delete}, {"Insert",Keys.Insert}, {"Home",Keys.Home}, {"End",Keys.End},
        {"PageUp",Keys.PageUp}, {"PageDown",Keys.PageDown}, {"ArrowLeft",Keys.Left},
        {"ArrowRight",Keys.Right}, {"ArrowUp",Keys.Up}, {"ArrowDown",Keys.Down}
    };

    private static bool Flag(Dictionary<string, object> data, string name)
    {
        object value;
        return data.TryGetValue(name, out value) && Object.Equals(value, true);
    }

    private static void ApplyKey(Dictionary<string, object> data)
    {
        if (Paused) return;
        var modifiers = new List<Keys>();
        if (Flag(data, "ctrl")) modifiers.Add(Keys.ControlKey);
        if (Flag(data, "alt")) modifiers.Add(Keys.Menu);
        if (Flag(data, "meta")) modifiers.Add(Keys.LWin);
        string key = TextValue(data, "key");
        Keys target;
        int fn;
        if (!NamedKeys.TryGetValue(key, out target))
        {
            if (key.StartsWith("F", StringComparison.Ordinal) && Int32.TryParse(key.Substring(1), out fn) && fn >= 1 && fn <= 12)
                target = Keys.F1 + fn - 1;
            else if (key.Length == 1 && modifiers.Count == 0)
            {
                SendUnicode(key[0]);
                return;
            }
            else if (key.Length == 1)
            {
                string code = TextValue(data, "code");
                if (code.Length == 4 && code.StartsWith("Key", StringComparison.Ordinal) && code[3] >= 'A' && code[3] <= 'Z') target = (Keys)code[3];
                else if (code.Length == 6 && code.StartsWith("Digit", StringComparison.Ordinal) && code[5] >= '0' && code[5] <= '9') target = (Keys)code[5];
                else
                {
                    short translated = VkKeyScanW(key[0]);
                    if (translated == -1) return;
                    target = (Keys)(translated & 255);
                }
            }
            else return;
        }
        if (Flag(data, "shift")) modifiers.Add(Keys.ShiftKey);
        foreach (var modifier in modifiers) keybd_event((byte)modifier, 0, 0, UIntPtr.Zero);
        keybd_event((byte)target, 0, 0, UIntPtr.Zero);
        keybd_event((byte)target, 0, 2, UIntPtr.Zero);
        for (int i = modifiers.Count - 1; i >= 0; i--) keybd_event((byte)modifiers[i], 0, 2, UIntPtr.Zero);
    }

    private static void SendUnicode(char value)
    {
        var input = new[] { new Input { Type = 1, Data = new InputData { Key = new KeyboardInput { Scan = value, Flags = 4 } } },
            new Input { Type = 1, Data = new InputData { Key = new KeyboardInput { Scan = value, Flags = 6 } } } };
        SendInput((uint)input.Length, input, Marshal.SizeOf(typeof(Input)));
    }

    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Key;
        [FieldOffset(0)] public MouseInput Mouse;
    }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] input, int size);
    [DllImport("user32.dll")] private static extern short VkKeyScanW(char value);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int x, int y, uint data, UIntPtr extra);
}
