// GameOverlayMonitor — оверлей мониторинга для игр (Windows 10/11)
// GPU: название, загрузка, температура, частоты ядра/памяти, VRAM, ватты
// CPU: загрузка, температура, частота, ватты
// RAM: занято, загрузка, скорость
// FPS, время кадра, разрешение
//
// Оверлей показывается только на мониторе, где запущена игра; значок — в трее (там же «Настройки»).
// Горячие клавиши:  Ctrl+Alt+H — скрыть/показать,  Ctrl+Alt+M — минимальный режим,  Ctrl+Alt+Q — выход

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using LibreHardwareMonitor.Hardware;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using static GameOverlayMonitor.UiLanguage;

namespace GameOverlayMonitor
{
    // ======================= НАСТРОЙКИ =======================
    static class Config
    {
        // Внешний вид (заголовок, логотип, порядок, цвета, размер) настраивается в окне «Настройки» из трея
        public const double Margin = 8;           // отступ от угла монитора игры
        public const int UiUpdateMs = 500;        // обновление оверлея
        public const int SensorUpdateMs = 1000;   // опрос датчиков
        public const string FontName = "Segoe UI";
        public const int FpsHistorySec = 60;      // окно для AVG / 1% Low / 0.1% Low
        public const bool ShowLimits = false;

        // ---- Пороги цвета по состоянию: ниже Warn — зелёный, от Warn — жёлтый, от Crit — красный
        public const double LoadWarn = 60, LoadCrit = 90;        // загрузка GPU / CPU, %
        public const double MemWarn = 70, MemCrit = 90;          // заполнение ОЗУ / видеопамяти, %
        public const double GpuTempWarn = 70, GpuTempCrit = 85;  // °C, если предел температуры неизвестен
        public const double CpuTempWarn = 70, CpuTempCrit = 85;
        public const double TempWarnBelowLimit = 25, TempCritBelowLimit = 10; // если предел известен: за 25 / 10 °C до него
        public const double PowerWarn = 75, PowerCrit = 95;      // потребление в % от лимита (если лимит известен)
        public const double FpsGood = 60, FpsBad = 30;           // FPS: от 60 — зелёный, ниже 30 — красный     // показывать «текущее / предел» (например 2737 / 2850 МГц)

        // Процессы, которые рисуют кадры, но не являются играми (на них оверлей не привязывается)
        public static readonly string[] NotGames =
        {
            "explorer", "dwm", "chrome", "msedge", "msedgewebview2", "firefox", "opera", "opera_gx", "brave", "browser",
            "vivaldi", "yandex", "discord", "steam", "steamwebhelper", "epicgameslauncher", "battle.net", "eadesktop",
            "code", "devenv", "rider64", "idea64", "telegram", "obs64", "obs32", "applicationframehost", "searchhost",
            "shellexperiencehost", "startmenuexperiencehost", "textinputhost", "spotify", "vlc", "mpc-hc64", "mpv",
            "potplayermini64", "windowsterminal", "teams", "ms-teams", "slack", "zoom", "nvidia overlay",
            "radeonsoftware", "msiafterburner", "rtss", "gameoverlaymonitor", "photos", "systemsettings"
        };

        // ---- Аппаратные пределы вручную (0 = определять автоматически / не показывать).
        // Для NVIDIA пределы GPU берутся из драйвера сами. Для процессора Windows не сообщает
        // частоту буста и лимит мощности, поэтому впишите их из спецификации своего CPU.
        // AMD Radeon RX 7700 XT (у AMD драйвер пределы не отдаёт, поэтому заданы вручную)
        public const int GpuMaxClockMhz    = 2544;  // буст до 2544 MHz
        public const int GpuMaxMemClockMhz = 2250;  // GDDR6 18 Gbps = 2250 MHz (как в Adrenalin)
        public const int GpuMaxPowerW      = 245;   // TBP 245 W
        public const int GpuMaxTempC       = 110;   // предел Junction (Hot Spot) 110°C
        public const bool GpuUseHotSpot    = true;  // показывать температуру Hot Spot (к ней относится предел 110°C)
        public const int CpuMaxClockMhz = 4200;  // Ryzen 5 3600: буст до 4.2 GHz
        public const int CpuMaxPowerW   = 88;    // Ryzen 5 3600: PPT 88 W (TDP 65 W)
        public const int CpuMaxTempC    = 95;    // Ryzen 5 3600: TjMax 95°C
    }
    // =========================================================

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Initialize();
            if (args is ["--install-pawnio"])
            {
                PawnIoSetup.Run();
                return;
            }

            using var mutex = new Mutex(true, "GameOverlayMonitor_SingleInstance", out bool isNew);
            if (!isNew) return;

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.DispatcherUnhandledException += (s, e) => { Log.Write(e.Exception); e.Handled = true; };
            Settings.Current = Settings.Load();
            var overlay = new OverlayWindow(); // окно само покажется, когда будет найдена игра
            app.Run();
            GC.KeepAlive(overlay);
        }
    }

    static class Log
    {
        static readonly string PathFile = System.IO.Path.Combine(Settings.Dir, "overlay_errors.log");
        public static void Write(object msg)
        {
            try
            {
                Directory.CreateDirectory(Settings.Dir);
                File.AppendAllText(PathFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}");
            }
            catch { }
        }
    }

    // ---------------------- Данные датчиков ----------------------
    sealed class Stats
    {
        public string GpuName = "";
        public HardwareType GpuVendor;
        public float? GpuLoad, GpuTemp, GpuClock, GpuMemClock, GpuPower, VramUsedMb, VramTotalMb;
        public float? GpuClockMax, GpuMemClockMax, GpuPowerMax, GpuTempMax;
        public float? CpuClockMax, CpuPowerMax, CpuTempMax;
        public string CpuName = "";
        public float? CpuLoad, CpuTemp, CpuClock, CpuPower;
    }

    sealed class HardwareReader : IDisposable
    {
        readonly Computer _pc;
        public volatile Stats Current = new Stats();
        public readonly int? RamSpeed;
        public readonly string RamName = "";

        // Запасной способ узнать частоту CPU без драйвера (так же считает Диспетчер задач)
        System.Diagnostics.PerformanceCounter? _cpuPerf;
        float _cpuBaseMhz;

        public HardwareReader()
        {
            _pc = new Computer { IsCpuEnabled = true, IsGpuEnabled = true };
            _pc.Open();
            (RamSpeed, RamName) = ReadRamInfo();
            InitCpuClockFallback();
        }

        void InitCpuClockFallback()
        {
            try
            {
                using var q = new ManagementObjectSearcher("SELECT MaxClockSpeed FROM Win32_Processor");
                foreach (ManagementObject m in q.Get()) { _cpuBaseMhz = Convert.ToSingle(m["MaxClockSpeed"] ?? 0); break; }
                _cpuPerf = new System.Diagnostics.PerformanceCounter("Processor Information", "% Processor Performance", "_Total", true);
                _cpuPerf.NextValue(); // первый вызов всегда 0
            }
            catch (Exception ex) { Log.Write("CPU perf counter: " + ex.Message); _cpuPerf = null; }
        }

        float? CpuClockFallback()
        {
            try
            {
                if (_cpuPerf == null || _cpuBaseMhz <= 0) return null;
                float pct = _cpuPerf.NextValue();
                return pct > 0 ? _cpuBaseMhz * pct / 100f : null;
            }
            catch { return null; }
        }

        static string DdrType(int smbiosType) => smbiosType switch
        {
            20 => "DDR", 21 => "DDR2", 24 => "DDR3", 26 => "DDR4", 27 => "LPDDR",
            28 => "LPDDR2", 29 => "LPDDR3", 30 => "LPDDR4", 34 => "DDR5", 35 => "LPDDR5",
            _ => ""
        };

        // Производитель часто приходит в виде JEDEC-кода (например "80AD000080AD") — такие отбрасываем
        static string CleanVendor(string v)
        {
            v = v.Trim();
            if (v.Length == 0 || v.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase)) return "";
            if (v.All(Uri.IsHexDigit) && v.Length >= 4) return "";
            // "A-DATA Technology" -> "ADATA", "G.Skill International" -> "G.Skill" и т.п.
            if (v.StartsWith("A-DATA", StringComparison.OrdinalIgnoreCase)) return "ADATA";
            var first = v.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            return first.TrimEnd(',', '.');
        }

        // Пример результата: "2×16 GB DDR5 · Kingston KF560C36BBE-16"
        static (int?, string) ReadRamInfo()
        {
            try
            {
                using var q = new ManagementObjectSearcher(
                    "SELECT ConfiguredClockSpeed, Speed, Capacity, Manufacturer, PartNumber, SMBIOSMemoryType FROM Win32_PhysicalMemory");
                int best = 0;
                var modules = new List<(ulong cap, string vendor, string part, string type)>();
                foreach (ManagementObject m in q.Get())
                {
                    int v = Convert.ToInt32(m["ConfiguredClockSpeed"] ?? 0);
                    if (v == 0) v = Convert.ToInt32(m["Speed"] ?? 0);
                    best = Math.Max(best, v);

                    int t = 0;
                    try { t = Convert.ToInt32(m["SMBIOSMemoryType"] ?? 0); } catch { }
                    modules.Add((Convert.ToUInt64(m["Capacity"] ?? 0UL),
                                 CleanVendor(m["Manufacturer"]?.ToString() ?? ""),
                                 (m["PartNumber"]?.ToString() ?? "").Trim(),
                                 DdrType(t)));
                }

                var parts = modules
                    .GroupBy(x => (x.cap, x.vendor, x.part, x.type))
                    .Select(g =>
                    {
                        var k = g.Key;
                        string text = $"{g.Count()}×{k.cap / 1073741824UL} GB";
                        if (k.type != "") text += " " + k.type;
                        string model = $"{k.vendor} {k.part}".Trim();
                        if (model != "") text += " · " + model;
                        return text;
                    });
                return (best > 0 ? best : null, string.Join("  +  ", parts));
            }
            catch (Exception ex) { Log.Write(ex); return (null, ""); }
        }

        static IEnumerable<ISensor> All(IHardware hw) => hw.Sensors.Concat(hw.SubHardware.SelectMany(All));

        static void UpdateAll(IHardware hw)
        {
            hw.Update();
            foreach (var sub in hw.SubHardware) UpdateAll(sub);
        }

        // Ищет датчик по списку имён; если не нашёл — берёт максимум среди подходящих под фильтр
        static float? Pick(IHardware hw, SensorType type, string[] names, Func<ISensor, bool>? fallback = null)
        {
            // 0 у температуры/частоты/мощности = датчик не читается (например, нет драйвера PawnIO)
            bool zeroInvalid = type is SensorType.Temperature or SensorType.Clock or SensorType.Power;
            var list = All(hw).Where(s => s.SensorType == type && s.Value.HasValue && !float.IsNaN(s.Value.Value)
                                          && !(zeroInvalid && s.Value.Value <= 0)).ToList();
            foreach (var n in names)
            {
                var s = list.FirstOrDefault(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase));
                if (s != null) return s.Value;
            }
            if (fallback != null)
            {
                var f = list.Where(fallback).ToList();
                if (f.Count > 0) return f.Max(x => x.Value);
            }
            return null;
        }

        bool _nvmlTried;

        public static readonly bool PawnIoInstalled = CheckPawnIo();
        static bool CheckPawnIo()
        {
            // Ищем следы установки в нескольких местах: запись программы, служба драйвера, папка
            try
            {
                string[] keys =
                {
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO",
                    @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO",
                    @"SYSTEM\CurrentControlSet\Services\PawnIO"
                };
                foreach (var key in keys)
                {
                    using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key);
                    if (k != null) return true;
                }
                return Directory.Exists(System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO"));
            }
            catch { return true; }
        }

        static float? Override(int manual, float? auto) => manual > 0 ? manual : auto;

        // TjMax процессора: у Intel есть параметр датчика или пара "температура + Distance to TjMax"
        static float? TjMax(IHardware cpu)
        {
            var temps = All(cpu).Where(x => x.SensorType == SensorType.Temperature).ToList();
            foreach (var t in temps)
            {
                var prm = t.Parameters.FirstOrDefault(x => x.Name.StartsWith("TjMax", StringComparison.OrdinalIgnoreCase));
                if (prm != null && prm.Value > 0) return prm.Value;
            }
            foreach (var d in temps.Where(x => x.Value.HasValue && x.Name.Contains("Distance to TjMax", StringComparison.OrdinalIgnoreCase)))
            {
                string baseName = d.Name.Replace("Distance to TjMax", "", StringComparison.OrdinalIgnoreCase).Trim();
                var t = temps.FirstOrDefault(x => x.Value.HasValue && x.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase));
                if (t != null) return (float)Math.Round(t.Value!.Value + d.Value!.Value);
            }
            return null;
        }

        public void Update()
        {
            foreach (var hw in _pc.Hardware) UpdateAll(hw);
            var st = new Stats();

            // ---- GPU: предпочитаем дискретную (NVIDIA/AMD), затем с большим объёмом VRAM
            var gpu = _pc.Hardware
                .Where(h => h.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                .OrderByDescending(h => h.HardwareType != HardwareType.GpuIntel)
                .ThenByDescending(h => Pick(h, SensorType.SmallData, new[] { "GPU Memory Total" }) ?? 0)
                .FirstOrDefault();

            if (gpu != null)
            {
                st.GpuName = gpu.Name;
                if (gpu.HardwareType == HardwareType.GpuNvidia)
                {
                    if (!_nvmlTried) { _nvmlTried = true; Nvml.Init(gpu.Name); }
                }
                st.GpuVendor = gpu.HardwareType;
                st.GpuLoad = Pick(gpu, SensorType.Load, new[] { "GPU Core", "D3D 3D" });
                st.GpuTemp = Config.GpuUseHotSpot
                    ? Pick(gpu, SensorType.Temperature, new[] { "GPU Hot Spot", "GPU Hotspot", "GPU Junction" })
                    : null;
                st.GpuTemp ??= Pick(gpu, SensorType.Temperature, new[] { "GPU Core", "GPU Temperature" },
                                    s => !s.Name.Contains("Hot", StringComparison.OrdinalIgnoreCase));
                st.GpuClock = Pick(gpu, SensorType.Clock, new[] { "GPU Core" });
                st.GpuMemClock = Pick(gpu, SensorType.Clock, new[] { "GPU Memory" });
                st.GpuPower = Pick(gpu, SensorType.Power, new[] { "GPU Package", "GPU Board Power", "GPU Power", "GPU Total" }, s => true);
                st.VramUsedMb = Pick(gpu, SensorType.SmallData, new[] { "GPU Memory Used", "D3D Dedicated Memory Used" });
                st.VramTotalMb = Pick(gpu, SensorType.SmallData, new[] { "GPU Memory Total", "D3D Dedicated Memory Total" });

                if (gpu.HardwareType == HardwareType.GpuNvidia && Nvml.Ok)
                {
                    st.GpuClockMax = Nvml.MaxClock(0);          // NVML_CLOCK_GRAPHICS
                    st.GpuMemClockMax = Nvml.MaxClock(2);       // NVML_CLOCK_MEM
                    var mem = Nvml.Clock(2);                    // текущая частота памяти в той же шкале, что и предел
                    if (mem.HasValue) st.GpuMemClock = mem;
                    st.GpuPowerMax = Nvml.PowerLimitW();
                    st.GpuTempMax = Nvml.TempLimit();
                }
            }
            st.GpuClockMax = Override(Config.GpuMaxClockMhz, st.GpuClockMax);
            st.GpuMemClockMax = Override(Config.GpuMaxMemClockMhz, st.GpuMemClockMax);
            st.GpuPowerMax = Override(Config.GpuMaxPowerW, st.GpuPowerMax);
            st.GpuTempMax = Override(Config.GpuMaxTempC, st.GpuTempMax);

            // ---- CPU
            var cpu = _pc.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            if (cpu != null)
            {
                st.CpuName = cpu.Name;
                st.CpuLoad = Pick(cpu, SensorType.Load, new[] { "CPU Total" });
                st.CpuTemp = Pick(cpu, SensorType.Temperature,
                    new[] { "Core (Tctl/Tdie)", "CPU Package", "Package", "Tctl/Tdie", "Core Max", "Core Average" },
                    s => !s.Name.Contains("Distance", StringComparison.OrdinalIgnoreCase));
                // Максимальная частота среди ядер (как в большинстве оверлеев)
                st.CpuClock = Pick(cpu, SensorType.Clock, Array.Empty<string>(),
                    s => s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase));
                st.CpuPower = Pick(cpu, SensorType.Power, new[] { "Package", "CPU Package" });
                st.CpuTempMax = TjMax(cpu);
            }
            st.CpuClock ??= CpuClockFallback();
            st.CpuClockMax = Override(Config.CpuMaxClockMhz, null);
            st.CpuPowerMax = Override(Config.CpuMaxPowerW, null);
            st.CpuTempMax = Override(Config.CpuMaxTempC, st.CpuTempMax);

            Current = st;
        }

        public void Dispose() { try { _pc.Close(); } catch { } try { _cpuPerf?.Dispose(); } catch { } Nvml.Shutdown(); }
    }

    // ---------------------- NVML (драйвер NVIDIA): аппаратные пределы GPU ----------------------
    static class Nvml
    {
        const string Dll = "nvml.dll";
        [DllImport(Dll)] static extern int nvmlInit_v2();
        [DllImport(Dll)] static extern int nvmlShutdown();
        [DllImport(Dll)] static extern int nvmlDeviceGetCount_v2(out uint count);
        [DllImport(Dll)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr dev);
        [DllImport(Dll, CharSet = CharSet.Ansi)] static extern int nvmlDeviceGetName(IntPtr dev, StringBuilder name, uint len);
        [DllImport(Dll)] static extern int nvmlDeviceGetMaxClockInfo(IntPtr dev, int type, out uint mhz);
        [DllImport(Dll)] static extern int nvmlDeviceGetClockInfo(IntPtr dev, int type, out uint mhz);
        [DllImport(Dll)] static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr dev, out uint milliwatts);
        [DllImport(Dll)] static extern int nvmlDeviceGetTemperatureThreshold(IntPtr dev, int type, out uint temp);

        static IntPtr _dev;
        public static bool Ok { get; private set; }

        public static void Init(string gpuName)
        {
            try
            {
                if (!NativeLibrary.TryLoad("nvml.dll", out _))
                    NativeLibrary.TryLoad(System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        @"NVIDIA Corporation\NVSMI\nvml.dll"), out _);

                if (nvmlInit_v2() != 0) return;
                if (nvmlDeviceGetCount_v2(out uint count) != 0 || count == 0) return;

                IntPtr chosen = IntPtr.Zero;
                for (uint i = 0; i < count; i++)
                {
                    if (nvmlDeviceGetHandleByIndex_v2(i, out var dev) != 0) continue;
                    if (chosen == IntPtr.Zero) chosen = dev;
                    var sb = new StringBuilder(96);
                    if (nvmlDeviceGetName(dev, sb, (uint)sb.Capacity) == 0)
                    {
                        string n = sb.ToString();
                        if (gpuName.Contains(n, StringComparison.OrdinalIgnoreCase) || n.Contains(gpuName, StringComparison.OrdinalIgnoreCase))
                        { chosen = dev; break; }
                    }
                }
                _dev = chosen;
                Ok = _dev != IntPtr.Zero;
            }
            catch (Exception ex) { Log.Write("NVML: " + ex.Message); Ok = false; }
        }

        public static float? MaxClock(int type)
        {
            try { return nvmlDeviceGetMaxClockInfo(_dev, type, out uint v) == 0 && v > 0 ? v : null; } catch { return null; }
        }

        public static float? Clock(int type)
        {
            try { return nvmlDeviceGetClockInfo(_dev, type, out uint v) == 0 && v > 0 ? v : null; } catch { return null; }
        }

        // Текущий действующий лимит мощности (учитывает Power Limit, выставленный в Afterburner)
        public static float? PowerLimitW()
        {
            try { return nvmlDeviceGetEnforcedPowerLimit(_dev, out uint mw) == 0 && mw > 0 ? mw / 1000f : null; } catch { return null; }
        }

        // 3 = GPU_MAX (макс. рабочая), 1 = SLOWDOWN (начало троттлинга)
        public static float? TempLimit()
        {
            try
            {
                if (nvmlDeviceGetTemperatureThreshold(_dev, 3, out uint t) == 0 && t > 0) return t;
                if (nvmlDeviceGetTemperatureThreshold(_dev, 1, out t) == 0 && t > 0) return t;
            }
            catch { }
            return null;
        }

        public static void Shutdown()
        {
            if (!Ok) return;
            try { nvmlShutdown(); } catch { }
            Ok = false;
        }
    }

    // ---------------------- FPS через ETW ----------------------
    sealed class FpsInfo
    {
        public double Fps, Avg, Low1, Low01, FrameMs;
    }

    sealed class FrameTimeHistory
    {
        public const int WindowSeconds = 10;
        const int BucketMs = 50;
        public const int BucketCount = WindowSeconds * 1000 / BucketMs;
        readonly (long slot, double peak)[] _buckets = new (long, double)[BucketCount];

        public void Clear() => Array.Clear(_buckets);

        // Берём максимум, чтобы отдельный медленный кадр не пропал при обновлении оверлея.
        public void Add(double timeMs, double frameMs)
        {
            if (frameMs <= 0 || frameMs > WindowSeconds * 1000) return;
            long slot = (long)(timeMs / BucketMs);
            if (slot < 0) return;
            ref var bucket = ref _buckets[(int)(slot % BucketCount)];
            if (bucket.slot < slot || (bucket.slot == slot && bucket.peak < frameMs))
                bucket = (slot, frameMs);
        }

        public void CopyTo(double endMs, double[] samples)
        {
            long slot = (long)(endMs / BucketMs);
            for (int i = BucketCount - 1; i >= 0 && slot >= 0; i--, slot--)
            {
                var bucket = _buckets[(int)(slot % BucketCount)];
                if (bucket.slot == slot) samples[i] = bucket.peak;
            }
        }
    }

    sealed class FpsCounter : IDisposable
    {
        static readonly Guid DXGI = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
        static readonly Guid D3D9 = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9");

        sealed class Frames
        {
            public bool Dxgi;                                   // процесс шлёт DXGI — события D3D9 игнорируем
            public double LastT = -1;
            public readonly Queue<(double t, double dt)> Hist = new(); // интервалы между кадрами за Config.FpsHistorySec
            public readonly FrameTimeHistory FrameTimes = new();
            public long LastSeen;
        }

        readonly object _lock = new();
        readonly Dictionary<int, Frames> _procs = new();
        TraceEventSession? _session;
        public string? Error { get; private set; }

        public void Start()
        {
            try
            {
                _session = new TraceEventSession("GameOverlayMonitor_FPS") { StopOnDispose = true };
                _session.EnableProvider(DXGI, TraceEventLevel.Informational);
                _session.EnableProvider(D3D9, TraceEventLevel.Informational);
                _session.Source.AllEvents += OnEvent;
                new Thread(() =>
                {
                    try { _session.Source.Process(); } catch (Exception ex) { Log.Write(ex); }
                }) { IsBackground = true, Name = "ETW-FPS" }.Start();
            }
            catch (Exception ex) { Error = ex.Message; Log.Write(ex); }
        }

        void OnEvent(TraceEvent e)
        {
            int id = (int)e.ID;
            bool isDxgi;
            if (e.ProviderGuid == DXGI && (id == 42 || id == 55)) isDxgi = true;      // Present_Start / PresentMPO_Start
            else if (e.ProviderGuid == D3D9 && id == 1) isDxgi = false;               // D3D9 Present_Start
            else return;

            double t = e.TimeStampRelativeMSec;
            int pid = e.ProcessID;
            lock (_lock)
            {
                if (!_procs.TryGetValue(pid, out var f)) _procs[pid] = f = new Frames();
                if (isDxgi && !f.Dxgi) { f.Dxgi = true; f.Hist.Clear(); f.FrameTimes.Clear(); f.LastT = -1; }
                else if (!isDxgi && f.Dxgi) return;

                if (f.LastT >= 0)
                {
                    double dt = t - f.LastT;
                    if (dt > 0 && dt < 1000) f.Hist.Enqueue((t, dt));
                    f.FrameTimes.Add(t, dt);
                }
                f.LastT = t;
                double keep = Config.FpsHistorySec * 1000.0;
                while (f.Hist.Count > 0 && t - f.Hist.Peek().t > keep) f.Hist.Dequeue();
                f.LastSeen = Environment.TickCount64;
            }
        }

        // Процесс выводит кадры прямо сейчас
        public bool IsPresenting(int pid)
        {
            lock (_lock)
                return _procs.TryGetValue(pid, out var f) && f.Hist.Count >= 10
                       && Environment.TickCount64 - f.LastSeen < 2500;
        }

        public void CopyFrameTimes(int pid, double[] samples)
        {
            Array.Clear(samples);
            lock (_lock)
            {
                if (!_procs.TryGetValue(pid, out var f) || f.LastT < 0) return;
                long ageMs = Environment.TickCount64 - f.LastSeen;
                if (ageMs < FrameTimeHistory.WindowSeconds * 1000)
                    f.FrameTimes.CopyTo(f.LastT + ageMs, samples);
            }
        }

        public FpsInfo? Get(int pid)
        {
            double[] dts;
            lock (_lock)
            {
                if (!_procs.TryGetValue(pid, out var f)) return null;
                if (Environment.TickCount64 - f.LastSeen > 2500 || f.Hist.Count < 2) return null;
                dts = f.Hist.Select(x => x.dt).ToArray();
            }

            // Текущий FPS — по последней секунде
            double sum = 0; int n = 0;
            for (int i = dts.Length - 1; i >= 0 && sum < 1000; i--) { sum += dts[i]; n++; }
            if (sum <= 0) return null;

            var info = new FpsInfo { Fps = n * 1000.0 / sum, FrameMs = sum / n };
            info.Avg = dts.Length * 1000.0 / dts.Sum();

            // 1% / 0.1% Low — FPS по 99-му / 99.9-му перцентилю времени кадра
            Array.Sort(dts);
            info.Low1 = 1000.0 / dts[(int)Math.Round(0.99 * (dts.Length - 1))];
            info.Low01 = 1000.0 / dts[(int)Math.Round(0.999 * (dts.Length - 1))];
            return info;
        }

        public void Prune()
        {
            lock (_lock)
            {
                long now = Environment.TickCount64;
                foreach (var pid in _procs.Where(p => now - p.Value.LastSeen > 10000).Select(p => p.Key).ToList())
                    _procs.Remove(pid);
            }
        }

        public void Dispose() { try { _session?.Dispose(); } catch { } }
    }

    // ---------------------- WinAPI ----------------------
    static class Native
    {
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
        public const int WM_HOTKEY = 0x0312;
        public const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_NOREPEAT = 0x4000;
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10;
        const uint MONITOR_DEFAULTTOPRIMARY = 1, MONITOR_DEFAULTTONEAREST = 2;
        const uint GA_ROOT = 2;

        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

        public static IntPtr Root(IntPtr h) { var r = GetAncestor(h, GA_ROOT); return r != IntPtr.Zero ? r : h; }

        public static bool ClientAtLeast(IntPtr h, int w, int hh) =>
            GetClientRect(h, out var r) && r.Right - r.Left >= w && r.Bottom - r.Top >= hh;

        // Ставит окно overlay в выбранный угол монитора, на котором находится target (или основного монитора)
        public static void PlaceOnMonitorOf(IntPtr overlay, IntPtr target, Corner corner, double marginDip)
        {
            var mon = target != IntPtr.Zero ? MonitorFromWindow(target, MONITOR_DEFAULTTONEAREST)
                                            : MonitorFromWindow(IntPtr.Zero, MONITOR_DEFAULTTOPRIMARY);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(mon, ref mi) || !GetWindowRect(overlay, out var wr)) return;

            int w = wr.Right - wr.Left, h = wr.Bottom - wr.Top;
            uint dpi = 96;
            try { dpi = GetDpiForWindow(overlay); } catch { }
            int m = (int)Math.Round(marginDip * (dpi == 0 ? 96 : dpi) / 96.0);
            var rc = mi.rcMonitor;
            int x = corner is Corner.TopLeft or Corner.BottomLeft ? rc.Left + m : rc.Right - w - m;
            int y = corner is Corner.TopLeft or Corner.TopRight ? rc.Top + m : rc.Bottom - h - m;

            uint flags = SWP_NOSIZE | SWP_NOACTIVATE;
            if (wr.Left == x && wr.Top == y) flags |= SWP_NOMOVE;
            SetWindowPos(overlay, HWND_TOPMOST, x, y, 0, 0, flags); // заодно держим поверх всех окон
        }

        public static MEMORYSTATUSEX Memory()
        {
            var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            GlobalMemoryStatusEx(ref m);
            return m;
        }
    }

    // ---------------------- Пользовательские настройки ----------------------
    // Хранятся в %AppData%\GameOverlayMonitor\settings.json, меняются через окно «Настройки» в трее
    enum Corner { TopLeft, TopRight, BottomLeft, BottomRight }

    sealed class ItemCfg
    {
        public string Id { get; set; } = "";
        public bool Visible { get; set; } = true;
        public string Color { get; set; } = "#FFFFFF";   // цвет значения
    }

    sealed class SectionCfg
    {
        public string Id { get; set; } = "";
        public bool Visible { get; set; } = true;
        public string Color { get; set; } = "#FFFFFF";   // цвет заголовка блока и подписей
        public List<ItemCfg> Items { get; set; } = new();
    }

    sealed class OverlaySettings
    {
        public Corner Corner { get; set; } = Corner.TopLeft;
        public bool ShowWithoutGame { get; set; }
        public bool StateColors { get; set; } = true;     // цвет значений по состоянию: зелёный / жёлтый / красный
        public bool Compact { get; set; }                 // минимальный режим: только самое основное
        public string? Title { get; set; } // null = стандартный заголовок на языке приложения
        public string Subtitle { get; set; } = "";
        public string LogoPath { get; set; } = "";       // картинка справа в шапке (копируется в папку настроек)
        public double LogoHeight { get; set; } = 64;
        public double FontSize { get; set; } = 14;
        public double PanelWidth { get; set; } = 290;
        public string BackgroundColor { get; set; } = "#101319";
        public int BackgroundAlpha { get; set; } = 225;
        public string ColorGood { get; set; } = "#3BFF5A";   // состояние: норма
        public string ColorMid { get; set; } = "#FFD83A";    // состояние: среднее
        public string ColorBad { get; set; } = "#FF4A4A";    // состояние: максимум / критично
        public List<SectionCfg> Sections { get; set; } = new();
    }

    static class Settings
    {
        public const string FrameTimeId = "fps.frametime";
        public const string NormalColor = "normal";
        public static OverlaySettings Current = Defaults();

        public static string ItemColor(ItemCfg item) =>
            item.Id == FrameTimeId && (item.Color == NormalColor || string.IsNullOrWhiteSpace(item.Color))
                ? Current.ColorGood : item.Color;

        public static readonly string Dir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GameOverlayMonitor");
        static readonly string FilePath = System.IO.Path.Combine(Dir, "settings.json");

        static readonly System.Text.Json.JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

        // Названия блоков и строк для окна настроек
        public static readonly Dictionary<string, string> Names = new()
        {
            ["header"] = L("Шапка (заголовок и логотип)", "Header (title and logo)"),
            ["gpu"] = L("Видеокарта", "Graphics card"), ["cpu"] = L("Процессор", "Processor"), ["ram"] = L("ОЗУ", "RAM"), ["fps"] = "FPS",
            ["gpu.load"] = L("Загрузка", "Usage"), ["gpu.temp"] = L("Температура", "Temperature"), ["gpu.clock"] = L("Частота", "Core clock"),
            ["gpu.mem"] = L("Память GPU", "Memory clock"), ["gpu.power"] = L("Потребление", "Power"), ["gpu.vram"] = L("Видеопамять", "VRAM"),
            ["cpu.load"] = L("Загрузка", "Usage"), ["cpu.temp"] = L("Температура", "Temperature"), ["cpu.clock"] = L("Частота", "Clock"), ["cpu.power"] = L("Потребление", "Power"),
            ["ram.used"] = L("Использовано", "Used"), ["ram.load"] = L("Загрузка", "Usage"), ["ram.speed"] = L("Скорость", "Speed"),
            ["fps.value"] = L("FPS (крупно)", "FPS (large)"), ["fps.stats"] = L("AVG / 1% Low / 0.1% Low / время кадра", "AVG / 1% Low / 0.1% Low / frame time"),
            ["fps.window"] = L("Окно игры", "Game window"), [FrameTimeId] = L("График Frametime", "Frametime graph"),
        };

        public static OverlaySettings Defaults()
        {
            static ItemCfg I(string id, string color = "#FFFFFF") => new ItemCfg { Id = id, Color = color };
            return new OverlaySettings
            {
                Sections = new()
                {
                    new SectionCfg { Id = "header", Color = "#FF7A1A" },
                    new SectionCfg { Id = "gpu", Color = "#5FD93A", Items = { I("gpu.load", "#3BFF5A"), I("gpu.temp"), I("gpu.clock"), I("gpu.mem"), I("gpu.power"), I("gpu.vram") } },
                    new SectionCfg { Id = "cpu", Color = "#3FA2FF", Items = { I("cpu.load", "#FF6E8E"), I("cpu.temp"), I("cpu.clock"), I("cpu.power") } },
                    new SectionCfg { Id = "ram", Color = "#B9A0FF", Items = { I("ram.used"), I("ram.load"), I("ram.speed") } },
                    new SectionCfg { Id = "fps", Color = "#FFFFFF", Items = { I("fps.value", "#FFA21F"), I("fps.stats"), I("fps.window"), I(FrameTimeId, NormalColor) } },
                }
            };
        }

        // Дополняет загруженные настройки недостающими блоками/строками (после обновления программы)
        static void Normalize(OverlaySettings s)
        {
            var def = Defaults();
            s.Sections ??= new();
            s.Sections.RemoveAll(x => x == null || def.Sections.All(d => d.Id != x.Id));
            s.Sections = s.Sections.GroupBy(x => x.Id).Select(g => g.First()).ToList();
            foreach (var d in def.Sections)
            {
                var sec = s.Sections.FirstOrDefault(x => x.Id == d.Id);
                if (sec == null) { s.Sections.Add(d); continue; }
                sec.Items ??= new();
                sec.Items.RemoveAll(x => x == null || d.Items.All(di => di.Id != x.Id));
                sec.Items = sec.Items.GroupBy(x => x.Id).Select(g => g.First()).ToList();
                foreach (var di in d.Items.Where(di => sec.Items.All(x => x.Id != di.Id))) sec.Items.Add(di);
            }
            s.FontSize = Math.Clamp(s.FontSize, 9, 30);
            s.PanelWidth = Math.Clamp(s.PanelWidth, 180, 600);
            s.LogoHeight = Math.Clamp(s.LogoHeight, 20, 200);
            s.BackgroundAlpha = Math.Clamp(s.BackgroundAlpha, 0, 255);
            s.ColorGood ??= "#3BFF5A"; s.ColorMid ??= "#FFD83A"; s.ColorBad ??= "#FF4A4A";
            // В старых настройках стандартный русский заголовок сохранялся как обычная строка.
            if (s.Title == "Мониторинг") s.Title = null;
            s.Subtitle ??= ""; s.LogoPath ??= "";
        }

        public static OverlaySettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var s = System.Text.Json.JsonSerializer.Deserialize<OverlaySettings>(File.ReadAllText(FilePath), Json);
                    if (s != null) { Normalize(s); return s; }
                }
            }
            catch (Exception ex) { Log.Write("Settings load: " + ex.Message); }
            return Defaults();
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(FilePath, System.Text.Json.JsonSerializer.Serialize(Current, Json));
            }
            catch (Exception ex) { Log.Write("Settings save: " + ex.Message); }
        }

        public static OverlaySettings Clone(OverlaySettings s) =>
            System.Text.Json.JsonSerializer.Deserialize<OverlaySettings>(System.Text.Json.JsonSerializer.Serialize(s, Json), Json)!;

        public static Color ParseColor(string hex, Color fallback)
        {
            try { return (Color)ColorConverter.ConvertFromString(hex); } catch { return fallback; }
        }

        public static Brush BrushOf(string hex)
        {
            var b = new SolidColorBrush(ParseColor(hex, Colors.White));
            b.Freeze();
            return b;
        }
    }

    sealed class FrameTimeGraph : FrameworkElement
    {
        public const int ScaleMs = 50;
        public const double GuideMs = 1000.0 / 60;
        readonly Brush _barBrush;
        readonly Pen _guide;
        public readonly double[] Samples = new double[FrameTimeHistory.BucketCount];

        public FrameTimeGraph(Brush barBrush, Brush guideBrush)
        {
            _barBrush = barBrush;
            _guide = new Pen(guideBrush, 1) { DashStyle = DashStyles.Dash };
            _guide.Freeze();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double width = ActualWidth, height = ActualHeight;
            if (width <= 0 || height <= 0) return;
            double step = width / Samples.Length;
            double barWidth = Math.Min(width, Math.Max(1, step - 0.25));
            for (int i = 0; i < Samples.Length; i++)
            {
                if (Samples[i] <= 0) continue;
                double h = height * Math.Min(1, Samples[i] / ScaleMs);
                double x = Math.Min(i * step, width - barWidth);
                dc.DrawRectangle(_barBrush, null, new Rect(x, height - h, barWidth, h));
            }
            double guideY = height * (1 - GuideMs / ScaleMs);
            dc.DrawLine(_guide, new Point(0, guideY), new Point(width, guideY));
        }
    }

    // ---------------------- Окно-оверлей ----------------------
    sealed class OverlayWindow : Window
    {
        static readonly string Mhz = L("МГц", "MHz"), Watts = L("Вт", "W"), Gb = L("ГБ", "GB"), Ms = L("мс", "ms");
        static OverlaySettings S => Settings.Current;

        static Brush B(uint rgb) { var b = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)); b.Freeze(); return b; }

        static readonly Brush White = B(0xFFFFFF);
        // Цвета состояний — из настроек, обновляются в Rebuild()
        static Brush Green = B(0x3BFF5A), Yellow = B(0xFFD83A), Red = B(0xFF4A4A);
        static readonly Brush HintColor = B(0x9AA0AA);
        static readonly Brush SeparatorBrush = B(0x3C414C);

        readonly StackPanel _panel = new StackPanel();
        readonly Border _frame;
        readonly HardwareReader? _hw;
        readonly FpsCounter _fps = new FpsCounter();
        readonly DispatcherTimer _timer;
        readonly int _ownPid = Environment.ProcessId;
        volatile bool _running = true;
        IntPtr _hwnd;
        int _tick;

        // Игра, к монитору которой привязан оверлей
        IntPtr _gameHwnd;
        int _gamePid;
        string _gameExe = "";
        bool _userHidden;
        readonly Dictionary<int, string> _exeNames = new();

        // Окно настроек открыто — показываем оверлей для предпросмотра
        public bool Preview;
        SettingsWindow? _settingsWnd;

        // Трей
        WinForms.NotifyIcon? _tray;
        WinForms.ToolStripMenuItem? _miShow, _miCompact;

        // Элементы текущей разметки (пересоздаются в Rebuild)
        readonly Dictionary<string, TextBlock> _values = new();
        readonly Dictionary<string, Brush> _valueBrush = new();
        TextBlock? _gpuName, _cpuName, _cpuHint;
        FrameTimeGraph? _frameTimeGraph;

        public OverlayWindow()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -10000; Top = -10000; // до первого позиционирования — за пределами экранов
            FontFamily = new FontFamily(Config.FontName);
            FontWeight = FontWeights.SemiBold;
            Foreground = White;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

            _frame = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromArgb(0xB0, 0x3A, 0x40, 0x4C)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 8),
                Child = _panel
            };
            Content = _frame;

            Rebuild();

            try { _hw = new HardwareReader(); }
            catch (Exception ex) { Log.Write(ex); }

            _fps.Start();

            if (_hw != null)
            {
                new Thread(() =>
                {
                    while (_running)
                    {
                        try { _hw.Update(); } catch (Exception ex) { Log.Write(ex); }
                        Thread.Sleep(Config.SensorUpdateMs);
                    }
                }) { IsBackground = true, Name = "Sensors" }.Start();
            }

            CreateTray();

            // Окно создаём сразу (нужно для горячих клавиш), а показываем только когда найдена игра
            new WindowInteropHelper(this).EnsureHandle();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Config.UiUpdateMs) };
            _timer.Tick += (s, e) => { try { Refresh(); } catch (Exception ex) { Log.Write(ex); } };
            _timer.Start();
        }

        // ================= разметка по настройкам =================
        public void Rebuild()
        {
            _panel.Children.Clear();
            _values.Clear();
            _valueBrush.Clear();
            _gpuName = _cpuName = _cpuHint = null;
            _frameTimeGraph = null;

            FontSize = S.FontSize;
            Green = Settings.BrushOf(S.ColorGood);
            Yellow = Settings.BrushOf(S.ColorMid);
            Red = Settings.BrushOf(S.ColorBad);
            var bg = Settings.ParseColor(S.BackgroundColor, Color.FromRgb(0x10, 0x13, 0x19));
            _frame.Background = new SolidColorBrush(Color.FromArgb((byte)S.BackgroundAlpha, bg.R, bg.G, bg.B));
            _frame.BorderThickness = new Thickness(S.BackgroundAlpha < 40 ? 0 : 1);
            _frame.Width = S.Compact ? double.NaN : S.PanelWidth;
            _frame.Padding = S.Compact ? new Thickness(8, 4, 8, 4) : new Thickness(12, 10, 12, 8);

            if (S.Compact) { BuildCompact(); return; }

            foreach (var sec in S.Sections.Where(x => x.Visible))
            {
                var color = Settings.BrushOf(sec.Color);
                var items = sec.Items.Where(x => x.Visible).ToList();
                foreach (var it in sec.Items) _valueBrush[it.Id] = Settings.BrushOf(Settings.ItemColor(it));

                switch (sec.Id)
                {
                    case "header":
                        BuildHeader(color);
                        continue; // после шапки разделителя нет
                    case "gpu":
                        _gpuName = SectionTitle(color);
                        break;
                    case "cpu":
                        _cpuName = SectionTitle(color);
                        _cpuHint = new TextBlock { FontSize = S.FontSize * 0.75, Foreground = HintColor, FontWeight = FontWeights.Normal, Visibility = Visibility.Collapsed };
                        _panel.Children.Add(_cpuHint);
                        break;
                    case "ram":
                        SectionTitle(color).Text = Settings.Names["ram"];
                        break;
                }

                foreach (var it in items)
                {
                    if (it.Id == "fps.value") FpsRow(color);
                    else if (it.Id == Settings.FrameTimeId) BuildFrameTimeRow(color);
                    else if (it.Id is "fps.stats" or "fps.window") SmallLine(it.Id);
                    else _values[it.Id] = Row(Settings.Names[it.Id], color);
                }
                Separator();
            }
        }

        // Минимальный режим: по строке на блок (порядок, видимость и цвета — из настроек)
        void BuildCompact()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            int r = 0;
            foreach (var sec in S.Sections.Where(x => x.Visible && x.Id != "header"))
            {
                string id = "c." + sec.Id;
                var fpsItem = sec.Items.FirstOrDefault(x => x.Id == "fps.value");
                _valueBrush[id] = sec.Id == "fps" && fpsItem != null ? Settings.BrushOf(fpsItem.Color) : White;
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var label = new TextBlock
                {
                    Text = sec.Id switch { "gpu" => "GPU", "cpu" => "CPU", "ram" => Settings.Names["ram"], _ => "FPS" },
                    Foreground = Settings.BrushOf(sec.Color), FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 12, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                var val = new TextBlock { Text = "—", FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
                if (sec.Id == "fps") val.FontSize = S.FontSize * 1.2;
                Grid.SetRow(label, r); Grid.SetRow(val, r); Grid.SetColumn(val, 1);
                grid.Children.Add(label); grid.Children.Add(val);
                _values[id] = val;
                r++;
            }
            _panel.Children.Add(grid);
        }

        void BuildHeader(Brush titleColor)
        {
            string logo = S.LogoPath;
            bool hasLogo = logo != "" && File.Exists(logo);
            string title = S.Title ?? DefaultTitle;
            if (title == "" && S.Subtitle == "" && !hasLogo) return;

            var head = TwoColumns();
            head.Margin = new Thickness(0, 0, 0, 8);

            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            if (title != "")
                titles.Children.Add(new TextBlock { Text = title, FontSize = S.FontSize * 1.45, FontWeight = FontWeights.Bold, Foreground = titleColor, TextWrapping = TextWrapping.Wrap });
            if (S.Subtitle != "")
                titles.Children.Add(new TextBlock { Text = S.Subtitle, FontSize = S.FontSize * 0.95, Foreground = titleColor, Margin = new Thickness(0, 2, 0, 0) });
            head.Children.Add(titles);

            if (hasLogo)
            {
                try
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; // не держать файл открытым
                    bmp.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreImageCache;
                    bmp.UriSource = new Uri(logo);
                    bmp.EndInit();
                    bmp.Freeze();
                    var img = new Image { Source = bmp, Height = S.LogoHeight, MaxWidth = S.PanelWidth * 0.5, Stretch = Stretch.Uniform, Margin = new Thickness(8, 0, 0, 0) };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    Grid.SetColumn(img, 1);
                    head.Children.Add(img);
                }
                catch (Exception ex) { Log.Write("Logo: " + ex.Message); }
            }
            _panel.Children.Add(head);
        }

        void FpsRow(Brush labelColor)
        {
            var g = TwoColumns();
            g.Margin = new Thickness(0, 2, 0, 0);
            g.Children.Add(new TextBlock { Text = "FPS", FontSize = S.FontSize * 1.6, FontWeight = FontWeights.Bold, Foreground = labelColor, VerticalAlignment = VerticalAlignment.Center });
            var val = new TextBlock { Text = "—", FontSize = S.FontSize * 1.9, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(val, 1);
            g.Children.Add(val);
            _panel.Children.Add(g);
            _values["fps.value"] = val;
        }

        void SmallLine(string id)
        {
            var tb = new TextBlock { FontSize = S.FontSize * 0.8, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = _valueBrush[id] };
            _panel.Children.Add(tb);
            _values[id] = tb;
        }

        void BuildFrameTimeRow(Brush labelColor)
        {
            const string id = Settings.FrameTimeId;
            var header = TwoColumns();
            header.Margin = new Thickness(0, 5, 0, 2);
            var caption = new TextBlock
            {
                Text = $"Frametime · {FrameTimeHistory.WindowSeconds} {L("с", "s")}",
                TextTrimming = TextTrimming.CharacterEllipsis, FontSize = S.FontSize * 0.8, Foreground = labelColor
            };
            var peak = new TextBlock { FontSize = caption.FontSize, Margin = new Thickness(4, 0, 0, 0) };
            Grid.SetColumn(peak, 1);
            header.Children.Add(caption);
            header.Children.Add(peak);
            _panel.Children.Add(header);
            _values[id] = peak;

            _frameTimeGraph = new FrameTimeGraph(_valueBrush[id], HintColor) { Height = 52 };
            _panel.Children.Add(new Border
            {
                BorderBrush = SeparatorBrush, BorderThickness = new Thickness(1), Child = _frameTimeGraph
            });
            _panel.Children.Add(new TextBlock
            {
                Text = $"0–{FrameTimeGraph.ScaleMs} {Ms} · {L("пунктир", "dashed line")}: {FrameTimeGraph.GuideMs.ToString("F1", Culture)} {Ms}",
                FontSize = S.FontSize * 0.7, Foreground = HintColor, TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        static Grid TwoColumns()
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            return g;
        }

        TextBlock SectionTitle(Brush color)
        {
            var tb = new TextBlock
            {
                FontSize = S.FontSize * 1.15, FontWeight = FontWeights.Bold, Foreground = color, Text = "…",
                Margin = new Thickness(0, 2, 0, 3), TextTrimming = TextTrimming.CharacterEllipsis
            };
            _panel.Children.Add(tb);
            return tb;
        }

        // Строка «подпись слева — значение справа»; возвращает TextBlock значения
        TextBlock Row(string label, Brush labelColor)
        {
            var g = TwoColumns();
            g.Children.Add(new TextBlock { Text = label, Foreground = labelColor, FontWeight = FontWeights.Normal });
            var val = new TextBlock { Text = "—", FontWeight = FontWeights.Bold, TextAlignment = TextAlignment.Right, Margin = new Thickness(8, 0, 0, 0) };
            Grid.SetColumn(val, 1);
            g.Children.Add(val);
            _panel.Children.Add(g);
            return val;
        }

        void Separator()
        {
            _panel.Children.Add(new Border { Height = 1, Background = SeparatorBrush, Margin = new Thickness(0, 7, 0, 6) });
        }

        // ================= форматирование =================
        static string N(float? v, string fmt) => v.HasValue ? v.Value.ToString(fmt, Culture) : "—";

        // warn — цвет предупреждения (перегрев и т.п.), иначе цвет строки из настроек
        void Set(string id, float? v, string fmt, string unit, float? limit = null, Brush? warn = null)
        {
            if (!_values.TryGetValue(id, out var tb)) return;
            tb.Foreground = warn ?? _valueBrush.GetValueOrDefault(id, White);
            if (!v.HasValue) { tb.Text = "—"; return; }
            string lim = Config.ShowLimits && limit is float l && l > 0 ? " / " + l.ToString(fmt, Culture) : "";
            tb.Text = v.Value.ToString(fmt, Culture) + lim + " " + unit;
        }

        void SetText(string id, string text, Brush? warn = null)
        {
            if (!_values.TryGetValue(id, out var tb)) return;
            tb.Text = text;
            tb.Foreground = warn ?? _valueBrush.GetValueOrDefault(id, White);
        }

        // Цвет по состоянию: зелёный — норма, жёлтый — среднее, красный — максимум/критично.
        // null = цвет строки из настроек. Если «цвет по состоянию» выключен, остаются только
        // предупреждения (жёлтый/красный) для важных показателей (alwaysWarn).
        static Brush? Level(double? v, double warn, double crit, bool alwaysWarn = false)
        {
            if (v is not double x || double.IsNaN(x)) return null;
            if (!S.StateColors) return !alwaysWarn ? null : x >= crit ? Red : x >= warn ? Yellow : null;
            return x >= crit ? Red : x >= warn ? Yellow : Green;
        }

        static Brush? TempLevel(float? t, float? limit, double warn, double crit)
        {
            if (limit is float l && l > 0) { warn = l - Config.TempWarnBelowLimit; crit = l - Config.TempCritBelowLimit; }
            return Level(t, warn, crit, true);
        }

        static double? Percent(float? v, float? max) => v is float a && max is float b && b > 0 ? a * 100.0 / b : null;

        static Brush? FpsLevel(double? fps)
        {
            if (fps is not double x) return null;
            if (!S.StateColors) return x < Config.FpsBad ? Red : null;
            return x >= Config.FpsGood ? Green : x >= Config.FpsBad ? Yellow : Red;
        }

        // Для минимального режима — худшее из состояний
        static Brush? Worst(params Brush?[] list) =>
            list.Contains(Red) ? Red : list.Contains(Yellow) ? Yellow : list.Contains(Green) ? Green : null;

        static string ShortName(string name, params string[] prefixes)
        {
            name = name.Replace("(R)", "").Replace("(TM)", "").Replace("  ", " ").Trim();
            foreach (var p in prefixes)
                if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) { name = name.Substring(p.Length).Trim(); break; }
            int i = name.IndexOf("-Core Processor", StringComparison.OrdinalIgnoreCase);
            if (i > 0) { int sp = name.LastIndexOf(' ', i); if (sp > 0) name = name.Substring(0, sp); }
            return name.Replace(" Processor", "").Trim();
        }

        string ExeName(int pid)
        {
            if (_exeNames.TryGetValue(pid, out var n)) return n;
            try { using var p = System.Diagnostics.Process.GetProcessById(pid); n = p.ProcessName; }
            catch { n = ""; }
            return _exeNames[pid] = n;
        }

        // ================= поиск игры =================
        bool LooksLikeGame(IntPtr hwnd, int pid)
        {
            if (pid == 0 || pid == _ownPid || !_fps.IsPresenting(pid)) return false;
            string exe = ExeName(pid);
            if (exe == "" || Config.NotGames.Contains(exe, StringComparer.OrdinalIgnoreCase)) return false;
            return Native.ClientAtLeast(hwnd, 640, 400);
        }

        void DetectGame()
        {
            IntPtr fg = Native.Root(Native.GetForegroundWindow());
            Native.GetWindowThreadProcessId(fg, out uint fpid);

            // Новая игра на переднем плане
            if (fg != IntPtr.Zero && fg != _gameHwnd && LooksLikeGame(fg, (int)fpid))
            {
                _gameHwnd = fg;
                _gamePid = (int)fpid;
                _gameExe = ExeName(_gamePid) + ".exe";
                UpdateTrayText();
                return;
            }

            // Игра закрылась
            if (_gameHwnd != IntPtr.Zero && (!Native.IsWindow(_gameHwnd) || !Native.IsWindowVisible(_gameHwnd)))
            {
                _exeNames.Remove(_gamePid);
                _gameHwnd = IntPtr.Zero; _gamePid = 0; _gameExe = "";
                UpdateTrayText();
            }
        }

        // ================= обновление =================
        public void Refresh()
        {
            DetectGame();
            if (++_tick % 20 == 0) _fps.Prune();

            bool gameOnScreen = _gameHwnd != IntPtr.Zero && !Native.IsIconic(_gameHwnd);
            bool show = Preview || (!_userHidden && (gameOnScreen || S.ShowWithoutGame));
            if (!show)
            {
                if (IsVisible) Hide();
                return;
            }

            UpdateValues();

            if (!IsVisible) { Show(); UpdateLayout(); }
            // Оверлей — только на мониторе игры (без игры — на мониторе активного окна)
            IntPtr target = gameOnScreen ? _gameHwnd : Native.Root(Native.GetForegroundWindow());
            if (target == _hwnd) target = IntPtr.Zero;
            Native.PlaceOnMonitorOf(_hwnd, target, S.Corner, Config.Margin);
        }

        void UpdateValues()
        {
            var s = _hw?.Current ?? new Stats();

            // GPU
            if (_gpuName != null)
                _gpuName.Text = _hw == null ? L("Нет доступа к датчикам", "Sensors unavailable")
                    : string.IsNullOrEmpty(s.GpuName) ? Settings.Names["gpu"] : ShortName(s.GpuName, "NVIDIA", "AMD", "Intel");
            var gpuLoadLvl = Level(s.GpuLoad, Config.LoadWarn, Config.LoadCrit);
            var gpuTempLvl = TempLevel(s.GpuTemp, s.GpuTempMax, Config.GpuTempWarn, Config.GpuTempCrit);
            var vramPct = Percent(s.VramUsedMb, s.VramTotalMb);
            Set("gpu.load", s.GpuLoad, "F0", "%", null, gpuLoadLvl);
            Set("gpu.temp", s.GpuTemp, "F0", "°C", s.GpuTempMax, gpuTempLvl);
            Set("gpu.clock", s.GpuClock, "F0", Mhz, s.GpuClockMax);
            Set("gpu.mem", s.GpuMemClock, "F0", Mhz, s.GpuMemClockMax);
            Set("gpu.power", s.GpuPower, "F1", Watts, s.GpuPowerMax, Level(Percent(s.GpuPower, s.GpuPowerMax), Config.PowerWarn, Config.PowerCrit));
            SetText("gpu.vram", s.VramUsedMb is float used
                ? N(used / 1024f, "F1") + (s.VramTotalMb is float total && total > 0 ? " / " + N(total / 1024f, "F1") : "") + " " + Gb
                : "—", Level(vramPct, Config.MemWarn, Config.MemCrit, true));

            // CPU
            if (_cpuName != null)
                _cpuName.Text = string.IsNullOrEmpty(s.CpuName) ? Settings.Names["cpu"] : ShortName(s.CpuName, "AMD", "Intel Core", "Intel");
            if (_cpuHint != null)
            {
                string hint = s.CpuTemp != null || _hw == null ? ""
                    : HardwareReader.PawnIoInstalled ? L("нет данных от PawnIO", "No data from PawnIO")
                    : L("для температуры установите PawnIO", "Install PawnIO to read CPU temperature");
                _cpuHint.Text = hint;
                _cpuHint.Visibility = hint == "" ? Visibility.Collapsed : Visibility.Visible;
            }
            var cpuLoadLvl = Level(s.CpuLoad, Config.LoadWarn, Config.LoadCrit);
            var cpuTempLvl = TempLevel(s.CpuTemp, s.CpuTempMax, Config.CpuTempWarn, Config.CpuTempCrit);
            Set("cpu.load", s.CpuLoad, "F0", "%", null, cpuLoadLvl);
            Set("cpu.temp", s.CpuTemp, "F0", "°C", s.CpuTempMax, cpuTempLvl);
            Set("cpu.clock", s.CpuClock, "F0", Mhz, s.CpuClockMax);
            Set("cpu.power", s.CpuPower, "F1", Watts, s.CpuPowerMax, Level(Percent(s.CpuPower, s.CpuPowerMax), Config.PowerWarn, Config.PowerCrit));

            // ОЗУ
            var m = Native.Memory();
            double totalGb = m.ullTotalPhys / 1073741824.0;
            double usedGb = (m.ullTotalPhys - m.ullAvailPhys) / 1073741824.0;
            var ramLvl = Level(m.dwMemoryLoad, Config.MemWarn, Config.MemCrit, true);
            SetText("ram.used", $"{usedGb:F1} / {totalGb:F1} {Gb}", ramLvl);
            Set("ram.load", m.dwMemoryLoad, "F0", "%", null, ramLvl);
            Set("ram.speed", _hw?.RamSpeed, "F0", Mhz);

            // FPS — по процессу игры (даже если сейчас активно другое окно)
            int pid = _gamePid;
            if (pid == 0) { Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out uint p); pid = (int)p; }
            var f = pid != 0 && pid != _ownPid ? _fps.Get(pid) : null;
            if (f != null)
            {
                SetText("fps.value", f.Fps.ToString("F0", Culture), FpsLevel(f.Fps));
                SetText("fps.stats", $"AVG: {f.Avg:F0}   1% Low: {f.Low1:F0}   0.1% Low: {f.Low01:F0}   FT: {f.FrameMs:F1} {Ms}");
            }
            else
            {
                SetText("fps.value", "—");
                SetText("fps.stats", "AVG: —   1% Low: —   0.1% Low: —   FT: —");
            }
            SetText("fps.window", L("Окно: ", "Window: ") + (_gameExe != "" ? _gameExe : "—"));
            if (_frameTimeGraph != null)
            {
                int graphPid = _gameHwnd != IntPtr.Zero && !Native.IsIconic(_gameHwnd) ? _gamePid : 0;
                _fps.CopyFrameTimes(graphPid, _frameTimeGraph.Samples);
                double peak = _frameTimeGraph.Samples.Max();
                SetText(Settings.FrameTimeId, L("Пик: ", "Peak: ") + (peak > 0 ? $"{peak:F1} {Ms}" : "—"));
                _frameTimeGraph.InvalidateVisual();
            }

            if (S.Compact)
            {
                SetText("c.gpu", $"{N(s.GpuLoad, "F0")} %   {N(s.GpuTemp, "F0")} °C", Worst(gpuLoadLvl, gpuTempLvl));
                SetText("c.cpu", $"{N(s.CpuLoad, "F0")} %   {N(s.CpuTemp, "F0")} °C", Worst(cpuLoadLvl, cpuTempLvl));
                SetText("c.ram", $"{m.dwMemoryLoad} %   {usedGb:F1} {Gb}", ramLvl);
                SetText("c.fps", f != null ? $"{f.Fps:F0}   1% Low {f.Low1:F0}" : "—", FpsLevel(f?.Fps));
            }
        }

        // ================= трей =================
        void CreateTray()
        {
            try
            {
                WinForms.Application.EnableVisualStyles();
                var menu = new WinForms.ContextMenuStrip();

                var settings = new WinForms.ToolStripMenuItem(L("Настройки…", "Settings…")) { Font = new Drawing.Font(WinForms.Control.DefaultFont, Drawing.FontStyle.Bold) };
                settings.Click += (s, e) => OpenSettings();
                menu.Items.Add(settings);

                _miShow = new WinForms.ToolStripMenuItem(L("Показывать оверлей", "Show overlay") + "  (Ctrl+Alt+H)") { Checked = true };
                _miShow.Click += (s, e) => ToggleUserHidden();
                menu.Items.Add(_miShow);

                _miCompact = new WinForms.ToolStripMenuItem(L("Минимальный режим", "Compact mode") + "  (Ctrl+Alt+M)") { Checked = S.Compact };
                _miCompact.Click += (s, e) => ToggleCompact();
                menu.Items.Add(_miCompact);

                menu.Items.Add(new WinForms.ToolStripSeparator());
                var exit = new WinForms.ToolStripMenuItem(L("Выход", "Exit") + "  (Ctrl+Alt+Q)");
                exit.Click += (s, e) => Close();
                menu.Items.Add(exit);

                Drawing.Icon? icon = null;
                try { if (Environment.ProcessPath != null) icon = Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }

                _tray = new WinForms.NotifyIcon
                {
                    Icon = icon ?? Drawing.SystemIcons.Application,
                    ContextMenuStrip = menu,
                    Visible = true
                };
                _tray.DoubleClick += (s, e) => OpenSettings();
                UpdateTrayText();
            }
            catch (Exception ex) { Log.Write("Tray: " + ex); }
        }

        void OpenSettings()
        {
            if (_settingsWnd != null) { _settingsWnd.Activate(); return; }
            _settingsWnd = new SettingsWindow(this);
            _settingsWnd.Closed += (s, e) => { _settingsWnd = null; Preview = false; SyncCompactMenu(); Rebuild(); Refresh(); };
            Preview = true;
            _settingsWnd.Show();
            _settingsWnd.Activate();
            Refresh();
        }

        void UpdateTrayText()
        {
            if (_tray == null) return;
            string t = AppName + " — " + (_gameExe != "" ? _gameExe : L("ожидание игры", "waiting for a game"));
            _tray.Text = t.Length > 63 ? t.Substring(0, 63) : t; // ограничение Windows
        }

        public void ToggleCompact()
        {
            S.Compact = !S.Compact;
            if (_settingsWnd == null) Settings.Save();   // при открытых настройках сохранится кнопкой «Сохранить»
            else _settingsWnd.SyncCompact();
            SyncCompactMenu();
            Rebuild();
            Refresh();
        }

        public void SyncCompactMenu() { if (_miCompact != null) _miCompact.Checked = S.Compact; }

        void ToggleUserHidden()
        {
            _userHidden = !_userHidden;
            if (_miShow != null) _miShow.Checked = !_userHidden;
            Refresh();
        }

        // ---- click-through, без фокуса, горячие клавиши
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwnd = new WindowInteropHelper(this).Handle;
            int ex = Native.GetWindowLong(_hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLong(_hwnd, Native.GWL_EXSTYLE,
                ex | Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);

            Native.RegisterHotKey(_hwnd, 1, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, 0x48); // Ctrl+Alt+H
            Native.RegisterHotKey(_hwnd, 2, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, 0x51); // Ctrl+Alt+Q
            Native.RegisterHotKey(_hwnd, 3, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, 0x4D); // Ctrl+Alt+M
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Native.WM_HOTKEY)
            {
                int id = wParam.ToInt32();
                if (id == 1) ToggleUserHidden();
                else if (id == 2) Close();
                else if (id == 3) ToggleCompact();
                handled = true;
            }
            return IntPtr.Zero;
        }

        protected override void OnClosed(EventArgs e)
        {
            _running = false;
            _timer.Stop();
            _settingsWnd?.Close();
            Native.UnregisterHotKey(_hwnd, 1);
            Native.UnregisterHotKey(_hwnd, 2);
            Native.UnregisterHotKey(_hwnd, 3);
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            _fps.Dispose();
            _hw?.Dispose();
            base.OnClosed(e);
            Application.Current?.Shutdown();
        }
    }

    // ---------------------- Окно настроек ----------------------
    // Все изменения сразу видны на оверлее; «Сохранить» — записать, «Отмена» / крестик — вернуть как было
    sealed class SettingsWindow : Window
    {
        readonly OverlayWindow _overlay;
        OverlaySettings _backup;
        bool _saved;

        readonly ListBox _sections = new ListBox { MinHeight = 170 };
        readonly ListBox _items = new ListBox { MinHeight = 170 };
        readonly TextBox _title = new TextBox(), _subtitle = new TextBox();
        readonly TextBlock _logoName = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        readonly ComboBox _corner = new ComboBox();
        readonly CheckBox _withoutGame = new CheckBox { Content = L("Показывать без игры", "Show without a game"), VerticalAlignment = VerticalAlignment.Center };
        readonly CheckBox _stateColors = new CheckBox { Content = L("Цвет значений по состоянию", "Color values by status"), VerticalAlignment = VerticalAlignment.Center };
        readonly CheckBox _compact = new CheckBox { Content = L("Минимальный режим", "Compact mode") + " (Ctrl+Alt+M)", VerticalAlignment = VerticalAlignment.Center };
        readonly Slider _font = Sl(9, 30), _width = Sl(180, 600), _alpha = Sl(0, 255), _logoH = Sl(20, 200);
        readonly Button _bgColor = new Button(), _cGood = new Button(), _cMid = new Button(), _cBad = new Button();
        readonly TextBlock _itemsHeader = new TextBlock { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
        bool _loading;

        static OverlaySettings S => Settings.Current;

        static Slider Sl(double min, double max) => new Slider
        {
            Minimum = min, Maximum = max, IsSnapToTickEnabled = true, TickFrequency = 1,
            VerticalAlignment = VerticalAlignment.Center, Width = 200
        };

        public SettingsWindow(OverlayWindow overlay)
        {
            _overlay = overlay;
            _backup = Settings.Clone(S);
            Title = $"{L("Настройки оверлея", "Overlay settings")} — {AppName} {typeof(Program).Assembly.GetName().Version!.ToString(3)}";
            Width = 780; Height = 720; MinWidth = 660; MinHeight = 600;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontSize = 13;
            Topmost = true;
            try { if (Environment.ProcessPath != null) Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath)!.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions()); } catch { }

            var root = new DockPanel { Margin = new Thickness(12) };

            // ---- кнопки внизу
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            var reset = Btn(L("Сбросить всё", "Reset all"), (s, e) =>
            {
                string logo = S.LogoPath;
                Settings.Current = Settings.Defaults();
                S.LogoPath = logo;
                LoadControls(); Apply();
            });
            reset.Margin = new Thickness(0, 0, 24, 0);
            buttons.Children.Add(reset);
            buttons.Children.Add(Btn(L("Сохранить", "Save"), (s, e) => { Settings.Save(); _backup = Settings.Clone(S); _saved = true; Close(); }, true));
            buttons.Children.Add(Btn(L("Отмена", "Cancel"), (s, e) => Close()));
            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(buttons);

            // ---- общие настройки
            var general = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            general.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            general.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            int row = 0;
            void AddRow(string label, UIElement el)
            {
                general.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 12, 3) };
                Grid.SetRow(l, row); general.Children.Add(l);
                if (el is FrameworkElement fe) fe.Margin = new Thickness(0, 3, 0, 3);
                Grid.SetRow(el, row); Grid.SetColumn(el, 1); general.Children.Add(el);
                row++;
            }

            AddRow(L("Заголовок", "Title"), _title);
            AddRow(L("Подзаголовок", "Subtitle"), _subtitle);

            var logoRow = new StackPanel { Orientation = Orientation.Horizontal };
            logoRow.Children.Add(Btn(L("Загрузить картинку…", "Load image…"), (s, e) => ChooseLogo()));
            logoRow.Children.Add(Btn(L("Убрать", "Remove"), (s, e) => { S.LogoPath = ""; LoadControls(); Apply(); }));
            logoRow.Children.Add(_logoName);
            AddRow(L("Логотип (справа)", "Logo (right side)"), logoRow);
            AddRow(L("Высота логотипа", "Logo height"), WithValue(_logoH));

            foreach (var c in new[] { L("Слева сверху", "Top left"), L("Справа сверху", "Top right"),
                L("Слева снизу", "Bottom left"), L("Справа снизу", "Bottom right") }) _corner.Items.Add(c);
            _corner.Width = 200; _corner.HorizontalAlignment = HorizontalAlignment.Left;
            var cornerRow = new WrapPanel();
            cornerRow.Children.Add(_corner);
            _withoutGame.Margin = new Thickness(16, 0, 0, 0);
            cornerRow.Children.Add(_withoutGame);
            _compact.Margin = new Thickness(16, 0, 0, 0);
            cornerRow.Children.Add(_compact);
            AddRow(L("Положение на экране", "Screen position"), cornerRow);

            var stateBox = new StackPanel();
            stateBox.Children.Add(_stateColors);
            var stateRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            foreach (var (label, btn, get, set) in new (string, Button, Func<string>, Action<string>)[]
            {
                (L("норма", "normal"), _cGood, () => S.ColorGood, v => S.ColorGood = v),
                (L("среднее", "warning"), _cMid, () => S.ColorMid, v => S.ColorMid = v),
                (L("критично", "critical"), _cBad, () => S.ColorBad, v => S.ColorBad = v),
            })
            {
                btn.Width = 50; btn.Height = 20; btn.Margin = new Thickness(6, 0, 18, 0);
                btn.ToolTip = L("Цвет: ", "Color: ") + label;
                btn.Click += (s, e) => { if (PickColor(get()) is string c) { set(c); LoadControls(); Apply(); } };
                stateRow.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
                stateRow.Children.Add(btn);
            }
            stateRow.Children.Add(Btn(L("По умолчанию", "Defaults"), (s, e) =>
            {
                var d = new OverlaySettings();
                S.ColorGood = d.ColorGood; S.ColorMid = d.ColorMid; S.ColorBad = d.ColorBad;
                LoadControls(); Apply();
            }));
            stateBox.Children.Add(stateRow);
            AddRow(L("Цвета", "Colors"), stateBox);
            AddRow(L("Размер шрифта", "Font size"), WithValue(_font));
            AddRow(L("Ширина панели", "Panel width"), WithValue(_width));
            var bgRow = new StackPanel { Orientation = Orientation.Horizontal };
            bgRow.Children.Add(WithValue(_alpha));
            _bgColor.Width = 60; _bgColor.Margin = new Thickness(16, 0, 0, 0);
            _bgColor.ToolTip = L("Цвет фона", "Background color");
            _bgColor.Click += (s, e) => { if (PickColor(S.BackgroundColor) is string c) { S.BackgroundColor = c; LoadControls(); Apply(); } };
            bgRow.Children.Add(new TextBlock { Text = L("цвет:", "color:"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) });
            bgRow.Children.Add(_bgColor);
            AddRow(L("Непрозрачность фона", "Background opacity"), bgRow);

            DockPanel.SetDock(general, Dock.Top);
            root.Children.Add(general);

            // ---- блоки и строки
            var lists = new Grid();
            lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });

            var left = new DockPanel();
            var lh = new TextBlock { Text = L("Блоки (галочка — показывать)", "Sections (check to show)"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
            DockPanel.SetDock(lh, Dock.Top); left.Children.Add(lh);
            var lb = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            lb.Children.Add(Btn(L("▲ Выше", "▲ Up"), (s, e) => MoveSection(-1)));
            lb.Children.Add(Btn(L("▼ Ниже", "▼ Down"), (s, e) => MoveSection(1)));
            lb.Children.Add(Btn(L("Цвет блока…", "Section color…"), (s, e) => SectionColor()));
            DockPanel.SetDock(lb, Dock.Bottom); left.Children.Add(lb);
            left.Children.Add(_sections);
            lists.Children.Add(left);

            var right = new DockPanel();
            DockPanel.SetDock(_itemsHeader, Dock.Top); right.Children.Add(_itemsHeader);
            var rb = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            rb.Children.Add(Btn(L("▲ Выше", "▲ Up"), (s, e) => MoveItem(-1)));
            rb.Children.Add(Btn(L("▼ Ниже", "▼ Down"), (s, e) => MoveItem(1)));
            rb.Children.Add(Btn(L("Цвет значения…", "Value color…"), (s, e) => ItemColor()));
            var useNormalColor = Btn(L("Как у нормы", "Use normal color"), (s, e) => UseNormalFrameTimeColor());
            useNormalColor.Visibility = Visibility.Collapsed;
            rb.Children.Add(useNormalColor);
            DockPanel.SetDock(rb, Dock.Bottom); right.Children.Add(rb);
            right.Children.Add(_items);
            Grid.SetColumn(right, 2);
            lists.Children.Add(right);

            root.Children.Add(lists);
            Content = root;

            // ---- события
            _title.TextChanged += (s, e) => { if (_loading) return; S.Title = _title.Text == DefaultTitle ? null : _title.Text; Apply(); };
            _subtitle.TextChanged += (s, e) => { if (_loading) return; S.Subtitle = _subtitle.Text; Apply(); };
            _corner.SelectionChanged += (s, e) => { if (_loading) return; S.Corner = (Corner)_corner.SelectedIndex; Apply(); };
            _withoutGame.Click += (s, e) => { S.ShowWithoutGame = _withoutGame.IsChecked == true; };
            _stateColors.Click += (s, e) => { S.StateColors = _stateColors.IsChecked == true; Apply(); };
            _compact.Click += (s, e) => { S.Compact = _compact.IsChecked == true; _overlay.SyncCompactMenu(); Apply(); };
            _font.ValueChanged += (s, e) => { if (_loading) return; S.FontSize = _font.Value; Apply(); };
            _width.ValueChanged += (s, e) => { if (_loading) return; S.PanelWidth = _width.Value; Apply(); };
            _alpha.ValueChanged += (s, e) => { if (_loading) return; S.BackgroundAlpha = (int)_alpha.Value; Apply(); };
            _logoH.ValueChanged += (s, e) => { if (_loading) return; S.LogoHeight = _logoH.Value; Apply(); };
            _sections.SelectionChanged += (s, e) => FillItems();
            _items.SelectionChanged += (s, e) => useNormalColor.Visibility =
                CurrentItem?.Id == Settings.FrameTimeId ? Visibility.Visible : Visibility.Collapsed;

            LoadControls();
            _sections.SelectedIndex = 0;
        }

        static Button Btn(string text, RoutedEventHandler click, bool isDefault = false)
        {
            var b = new Button { Content = text, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 6, 0), IsDefault = isDefault, MinWidth = 70 };
            b.Click += click;
            return b;
        }

        static UIElement WithValue(Slider sl)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal };
            var t = new TextBlock { Width = 40, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            sl.ValueChanged += (s, e) => t.Text = sl.Value.ToString("F0", CultureInfo.InvariantCulture);
            p.Children.Add(sl);
            p.Children.Add(t);
            return p;
        }

        static Border Swatch(string hex) => new Border
        {
            Width = 14, Height = 14, Margin = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(2),
            Background = Settings.BrushOf(hex), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center
        };

        void Apply() { _overlay.Rebuild(); _overlay.Refresh(); }

        public void SyncCompact() { _loading = true; _compact.IsChecked = S.Compact; _loading = false; }

        void LoadControls()
        {
            _loading = true;
            _title.Text = S.Title ?? DefaultTitle;
            _subtitle.Text = S.Subtitle;
            _logoName.Text = S.LogoPath != "" && File.Exists(S.LogoPath) ? System.IO.Path.GetFileName(S.LogoPath) : L("не выбран", "none selected");
            _corner.SelectedIndex = (int)S.Corner;
            _withoutGame.IsChecked = S.ShowWithoutGame;
            _compact.IsChecked = S.Compact;
            _stateColors.IsChecked = S.StateColors;
            _font.Value = S.FontSize;
            _width.Value = S.PanelWidth;
            _alpha.Value = S.BackgroundAlpha;
            _logoH.Value = S.LogoHeight;
            _bgColor.Background = Settings.BrushOf(S.BackgroundColor);
            _cGood.Background = Settings.BrushOf(S.ColorGood);
            _cMid.Background = Settings.BrushOf(S.ColorMid);
            _cBad.Background = Settings.BrushOf(S.ColorBad);
            _loading = false;
            FillSections(Math.Max(0, _sections.SelectedIndex));
        }

        // ---- списки блоков и строк
        void FillSections(int select)
        {
            _sections.Items.Clear();
            foreach (var sec in S.Sections)
            {
                var sc = sec;
                var cb = new CheckBox { IsChecked = sc.Visible, VerticalAlignment = VerticalAlignment.Center };
                cb.Click += (s, e) => { sc.Visible = cb.IsChecked == true; Apply(); };
                var p = new StackPanel { Orientation = Orientation.Horizontal };
                p.Children.Add(cb);
                p.Children.Add(Swatch(sc.Color));
                p.Children.Add(new TextBlock { Text = Settings.Names[sc.Id], VerticalAlignment = VerticalAlignment.Center });
                _sections.Items.Add(new ListBoxItem { Content = p, Padding = new Thickness(4, 3, 4, 3) });
            }
            _sections.SelectedIndex = Math.Min(select, S.Sections.Count - 1);
            FillItems();
        }

        SectionCfg? CurrentSection => _sections.SelectedIndex >= 0 && _sections.SelectedIndex < S.Sections.Count ? S.Sections[_sections.SelectedIndex] : null;
        ItemCfg? CurrentItem => CurrentSection is { } section && _items.SelectedIndex >= 0 && _items.SelectedIndex < section.Items.Count
            ? section.Items[_items.SelectedIndex] : null;

        void FillItems(int select = 0)
        {
            _items.Items.Clear();
            var sec = CurrentSection;
            if (sec == null) { _itemsHeader.Text = L("Строки блока", "Section rows"); return; }
            _itemsHeader.Text = sec.Items.Count > 0 ? string.Format(L("Строки блока «{0}»", "Rows in {0}"), Settings.Names[sec.Id])
                : L("У шапки нет строк — цвет блока задаёт цвет заголовка", "The header has no rows. Its section color sets the title color.");
            foreach (var it in sec.Items)
            {
                var ic = it;
                var cb = new CheckBox { IsChecked = ic.Visible, VerticalAlignment = VerticalAlignment.Center };
                cb.Click += (s, e) => { ic.Visible = cb.IsChecked == true; Apply(); };
                var p = new StackPanel { Orientation = Orientation.Horizontal };
                p.Children.Add(cb);
                p.Children.Add(Swatch(Settings.ItemColor(ic)));
                p.Children.Add(new TextBlock { Text = Settings.Names[ic.Id], VerticalAlignment = VerticalAlignment.Center });
                _items.Items.Add(new ListBoxItem { Content = p, Padding = new Thickness(4, 3, 4, 3) });
            }
            if (sec.Items.Count > 0) _items.SelectedIndex = Math.Clamp(select, 0, sec.Items.Count - 1);
        }

        void MoveSection(int d)
        {
            int i = _sections.SelectedIndex, j = i + d;
            if (i < 0 || j < 0 || j >= S.Sections.Count) return;
            (S.Sections[i], S.Sections[j]) = (S.Sections[j], S.Sections[i]);
            FillSections(j);
            Apply();
        }

        void MoveItem(int d)
        {
            var sec = CurrentSection;
            int i = _items.SelectedIndex, j = i + d;
            if (sec == null || i < 0 || j < 0 || j >= sec.Items.Count) return;
            (sec.Items[i], sec.Items[j]) = (sec.Items[j], sec.Items[i]);
            FillItems(j);
            Apply();
        }

        void SectionColor()
        {
            var sec = CurrentSection;
            if (sec == null || PickColor(sec.Color) is not string c) return;
            sec.Color = c;
            FillSections(_sections.SelectedIndex);
            Apply();
        }

        void ItemColor()
        {
            if (CurrentItem is not { } item || PickColor(Settings.ItemColor(item)) is not string color) return;
            item.Color = color;
            FillItems(_items.SelectedIndex);
            Apply();
        }

        void UseNormalFrameTimeColor()
        {
            if (CurrentItem is not { Id: Settings.FrameTimeId } item) return;
            item.Color = Settings.NormalColor;
            FillItems(_items.SelectedIndex);
            Apply();
        }

        string? PickColor(string current)
        {
            var c = Settings.ParseColor(current, Colors.White);
            using var dlg = new WinForms.ColorDialog { FullOpen = true, Color = Drawing.Color.FromArgb(c.R, c.G, c.B) };
            var owner = new WinForms.NativeWindow();
            owner.AssignHandle(new WindowInteropHelper(this).Handle);
            try
            {
                if (dlg.ShowDialog(owner) != WinForms.DialogResult.OK) return null;
                return $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}";
            }
            finally { owner.ReleaseHandle(); }
        }

        void ChooseLogo()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = L("Картинка для шапки оверлея", "Choose an overlay logo"),
                Filter = $"{L("Изображения", "Images")}|*.png;*.jpg;*.jpeg;*.bmp;*.gif|{L("Все файлы", "All files")}|*.*"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                // Копируем к себе, чтобы картинка не пропала, если исходный файл удалят
                Directory.CreateDirectory(Settings.Dir);
                foreach (var old in Directory.GetFiles(Settings.Dir, "logo_*")) { try { File.Delete(old); } catch { } }
                string dest = System.IO.Path.Combine(Settings.Dir,
                    $"logo_{DateTime.Now:yyyyMMddHHmmss}{System.IO.Path.GetExtension(dlg.FileName).ToLowerInvariant()}");
                File.Copy(dlg.FileName, dest, true);
                S.LogoPath = dest;
                // Если шапка была выключена — включаем
                var head = S.Sections.FirstOrDefault(x => x.Id == "header");
                if (head != null) head.Visible = true;
                LoadControls();
                Apply();
            }
            catch (Exception ex)
            {
                Log.Write("Logo copy: " + ex);
                MessageBox.Show(this, L("Не удалось загрузить картинку.", "The image could not be loaded."), AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            // Закрыли без сохранения — возвращаем прежние настройки
            if (!_saved) { Settings.Current = _backup; _overlay.Rebuild(); }
            base.OnClosed(e);
        }
    }
}
