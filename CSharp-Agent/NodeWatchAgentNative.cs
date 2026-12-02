using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

internal static partial class NodeWatchAgentNative
{
    private const int Port = 9000;
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 2800000 };


    private static readonly object LogLock = new object();
    private static volatile bool Paused;

    private static void PauseMonitoring(Action disableAutoStart)
    {
        Paused = true;
        if (disableAutoStart != null)
        {
            try
            {
                disableAutoStart();
                WriteLog("Автозапуск отключён по команде с сайта.");
            }
            catch (Exception error)
            {
                WriteLog("Не удалось отключить автозапуск: " + error.GetType().Name);
            }
        }
        WriteLog("Мониторинг приостановлен.");
    }

    private static void ResumeMonitoring(Action enableAutoStart)
    {
        if (enableAutoStart != null)
        {
            try
            {
                enableAutoStart();
                WriteLog("Автозапуск включён по команде с сайта.");
            }
            catch (Exception error)
            {
                WriteLog("Не удалось включить автозапуск: " + error.GetType().Name);
            }
        }
        Paused = false;
        WriteLog("Мониторинг возобновлён.");
    }

    private static void WriteLog(string message)
    {
        string path = Environment.GetEnvironmentVariable("NODEWATCH_LOG_FILE");
        if (String.IsNullOrEmpty(path))
        {
            Console.WriteLine(message);
            return;
        }
        lock (LogLock)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > 1000000)
                {
                    File.Delete(path + ".1");
                    File.Move(path, path + ".1");
                }
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static int Run(string[] args)
    {
        string token = Environment.GetEnvironmentVariable("NODEWATCH_TOKEN");
        if (args.Length != 2 || String.IsNullOrWhiteSpace(args[0]) ||
            String.IsNullOrWhiteSpace(args[1]) || String.IsNullOrWhiteSpace(token))
        {
            WriteLog("Укажите адрес сервера, имя узла и переменную NODEWATCH_TOKEN.");
            return 2;
        }

        ConfigureDpi();
        var screenThread = new Thread(() => ScreenLoop(args[0], args[1], token)) { IsBackground = true };
        screenThread.Start();
        int retry = 1;
        var sampler = new Metrics();
        while (true)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    var connect = client.ConnectAsync(args[0], Port);
                    if (!connect.Wait(5000))
                        throw new IOException("Истекло время подключения.");
                    client.ReceiveTimeout = 10000;
                    client.SendTimeout = 10000;
                    using (var stream = client.GetStream())
                    using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
                    {
                        bool acknowledged = false;
                        while (true)
                        {
                            var packet = Paused ? new Dictionary<string, object> {
                                { "type", "control" }, { "paused", true }
                            } : sampler.Read();
                            packet["name"] = args[1];
                            packet["token"] = token;
                            packet["remote_pause"] = true;
                            if (!Paused)
                            {
                                packet["presentation"] = true;
                                packet["remote_stop"] = true;
                            }
                            writer.WriteLine(Json.Serialize(packet));

                            var line = reader.ReadLine();
                            if (line == null)
                                throw new IOException("Сервер закрыл соединение.");
                            var ack = Json.Deserialize<Dictionary<string, object>>(line);
                            object type, intervalValue, command;
                            if (ack == null || !ack.TryGetValue("type", out type) ||
                                !Object.Equals(type, "ack") || !ack.TryGetValue("interval", out intervalValue) ||
                                !(intervalValue is int) || (int)intervalValue < 1 || (int)intervalValue > 60)
                                throw new IOException("Некорректный ответ сервера.");
                            if (!acknowledged)
                            {
                                WriteLog("Сервер подтвердил подключение.");
                                acknowledged = true;
                            }
                            retry = 1;
                            ack.TryGetValue("command", out command);
                            if (Object.Equals(command, "pause_agent"))
                            {
                                PauseMonitoring(NodeWatchLauncher.DisableAutoStart);
                            }
                            else if (Object.Equals(command, "resume_agent") && Paused)
                            {
                                ResumeMonitoring(NodeWatchLauncher.EnableAutoStart);
                                sampler.ResetNetwork();
                                continue;
                            }
                            if (Object.Equals(command, "stop_agent"))
                            {
                                StopSupervisor();
                                return 0;
                            }
                            if (!Paused)
                            {
                                if (Object.Equals(command, "reboot") || Object.Equals(command, "shutdown"))
                                    Power((string)command);
                                object material;
                                if (ack.TryGetValue("presentation", out material) && material is Dictionary<string, object>)
                                    ShowMaterial((Dictionary<string, object>)material);
                            }
                            Thread.Sleep((Paused ? 2 : (int)intervalValue) * 1000);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                if (!(e is IOException || e is SocketException || e is AggregateException ||
                    e is ArgumentException || e is InvalidOperationException))
                    throw;
                WriteLog(String.Format("Связь прервана. Повтор через {0} с.", retry));
                Thread.Sleep(retry * 1000);
                retry = Math.Min(retry * 2, 30);
            }
        }
    }

    private sealed class Metrics
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, Load;
            public ulong Total, Available, PageFile, AvailablePageFile, Virtual, AvailableVirtual, Extended;
        }

        private long idle, kernel, user, sent, received;
        private double networkTime;

        public Metrics()
        {
            GetSystemTimes(out idle, out kernel, out user);
        }

        public void ResetNetwork()
        {
            networkTime = 0;
        }

        public Dictionary<string, object> Read()
        {
            long nextIdle, nextKernel, nextUser;
            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
            if (!GetSystemTimes(out nextIdle, out nextKernel, out nextUser) ||
                !GlobalMemoryStatusEx(ref memory))
                throw new IOException("Не удалось прочитать системные метрики.");
            long total = nextKernel - kernel + nextUser - user;
            double cpu = total <= 0 ? 0 : 100.0 * (1 - (double)(nextIdle - idle) / total);
            idle = nextIdle;
            kernel = nextKernel;
            user = nextUser;
            var packet = new Dictionary<string, object> {
                { "cpu", Math.Round(Math.Max(0, Math.Min(100, cpu)), 1) },
                { "ram", memory.Load }, { "uptime", GetTickCount64() / 1000 }
            };

            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory));
                if (drive.TotalSize > 0)
                {
                    packet["disk"] = Math.Round(100.0 * (drive.TotalSize - drive.TotalFreeSpace) / drive.TotalSize, 1);
                    packet["disk_name"] = drive.Name.TrimEnd('\\');
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            try
            {
                long nextSent = 0, nextReceived = 0;
                foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;
                    var counters = adapter.GetIPStatistics();
                    nextSent += counters.BytesSent;
                    nextReceived += counters.BytesReceived;
                }
                double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                if (networkTime > 0 && now > networkTime)
                {
                    packet["net_up"] = Math.Round(Math.Max(0, nextSent - sent) / (now - networkTime) / 1024, 1);
                    packet["net_down"] = Math.Round(Math.Max(0, nextReceived - received) / (now - networkTime) / 1024, 1);
                }
                sent = nextSent;
                received = nextReceived;
                networkTime = now;
            }
            catch (NetworkInformationException) { ResetNetwork(); }
            ReadGpu(packet);
            return packet;
        }
    }
}
