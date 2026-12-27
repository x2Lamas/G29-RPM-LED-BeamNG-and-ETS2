// Lights the G29 rev LEDs from a game's live RPM, sent by the BeamNG mod (rpm_lights) or the ETS2 plugin (ets2-plugin.cpp).
// Only ever sends LED commands, so it cannot push the wheel or change force feedback.
// Build: build.cmd    Self-check without a wheel: RpmLights.exe --test (exit code 0 = pass)
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

static class Lights
{
    public const int Port = 47290; // keep in sync with rpmLights.lua and ets2-plugin.cpp
    static readonly double[] Steps = { 0.5, 0.62, 0.74, 0.84, 0.92 }; // share of max RPM where each LED pair turns on
    const double FlashAt = 0.96;
    const int FlashMs = 60;
    const int AbsFlashMs = 100;
    public const int AbsHoldMs = 300; // the game's ABS signal drops out between frames, so bridge short gaps

    // Played when the engine starts, after the Audi A7 light show: LED mask, then how long it stays (ms).
    static readonly int[,] Startup =
    {
        { 8, 80 }, { 12, 200 }, { 0, 320 }, { 8, 80 }, { 12, 240 }, { 0, 550 }, // orange sweeps outward twice
        { 16, 90 }, { 24, 90 }, { 28, 90 }, { 30, 90 }, { 31, 250 },            // fills from the middle out
        { 30, 80 }, { 29, 80 }, { 27, 80 }, { 23, 80 }, { 15, 80 }, { 31, 500 } // a gap runs from the ends to the middle
    };
    public const int MinOffMs = 300; // shorter "engine off" moments are car resets or signal blips, not a start

    // The animation's LEDs, or -1 when it is not playing.
    static int StartupMask(long startMs)
    {
        if (startMs < 0) return -1;
        for (int i = 0; i < Startup.GetLength(0); i++)
        {
            startMs -= Startup[i, 1];
            if (startMs < 0) return Startup[i, 0];
        }
        return -1;
    }

    // absMs: how long ABS has been active, or -1 when it is not
    // signals: 1 = left on, 2 = right on (both = hazards), 4 = indicator bulbs lit right now, 8 = engine running (not used here)
    // startMs: time since the engine started, or -1 when it is off or was already running
    public static int Mask(float rpm, float maxRpm, long absMs, int signals, long nowMs, long startMs = -1)
    {
        if (absMs >= 0) return absMs / AbsFlashMs % 2 == 0 ? 31 : 0;
        double share = maxRpm > 0 ? rpm / maxRpm : 0;
        if (share >= FlashAt) return nowMs / FlashMs % 2 == 0 ? 31 : 0;
        int startup = StartupMask(startMs);
        if (startup >= 0) return startup;
        int mask = 0;
        for (int i = 0; i < Steps.Length; i++) if (share >= Steps[i]) mask |= 1 << i;
        // Hazards blink the orange LEDs. Left/right alone is ignored: the wheel can only light both sides together.
        if ((signals & 3) == 3) mask = (signals & 4) != 0 ? mask | 12 : mask & ~12;
        return mask;
    }

    public static bool SelfCheck()
    {
        return Mask(1000, 7000, -1, 0, 0) == 0 && Mask(3500, 7000, -1, 0, 0) == 1 && Mask(6500, 7000, -1, 0, 0) == 31
            && Mask(6500, 13000, -1, 0, 0) == 1 && Mask(7000, 7000, -1, 0, 0) == 31 && Mask(7000, 7000, -1, 0, FlashMs) == 0
            && Mask(5000, 0, -1, 0, 0) == 0 && Mask(float.NaN, 7000, -1, 0, 0) == 0
            && Mask(1000, 7000, 0, 0, 0) == 31 && Mask(6500, 7000, AbsFlashMs, 0, 0) == 0
            && Mask(1000, 7000, -1, 5, 0) == 0 && Mask(6500, 7000, -1, 2, 0) == 31 && Mask(0, 0, -1, 7, 0) == 12
            && Mask(6500, 7000, -1, 3, 0) == 19 && Mask(1000, 7000, AbsFlashMs, 7, 0) == 0
            && Mask(800, 7000, -1, 8, 0, 0) == 8 && Mask(800, 7000, -1, 8, 0, 80) == 12 && Mask(800, 7000, -1, 8, 0, 1470) == 16
            && Mask(800, 7000, -1, 8, 0, 2900) == 31 && Mask(800, 7000, -1, 8, 0, 60000) == 0
            && Mask(800, 7000, AbsFlashMs, 8, 0, 80) == 0 && Mask(7000, 7000, -1, 8, FlashMs, 80) == 0;
    }
}

// The wheel's USB HID connection.
sealed class Wheel : IDisposable
{
    readonly FileStream stream;
    readonly int reportLength;

    Wheel(FileStream stream, int reportLength) { this.stream = stream; this.reportLength = reportLength; }

    public static Wheel Open()
    {
        Guid hid;
        HidD_GetHidGuid(out hid);
        IntPtr set = SetupDiGetClassDevs(ref hid, null, IntPtr.Zero, 0x12); // present devices, by interface
        if (set == new IntPtr(-1)) return null;
        try
        {
            var item = new InterfaceData { Size = Marshal.SizeOf(typeof(InterfaceData)) };
            for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hid, i, ref item); i++)
            {
                var detail = new InterfaceDetail { Size = 8 }; // the size Windows expects on 64-bit
                if (!SetupDiGetDeviceInterfaceDetail(set, ref item, ref detail, Marshal.SizeOf(detail), IntPtr.Zero, IntPtr.Zero)) continue;
                if (detail.Path.IndexOf("vid_046d&pid_c24f&mi_00", StringComparison.OrdinalIgnoreCase) < 0) continue;
                Wheel wheel = OpenPath(detail.Path);
                if (wheel != null) return wheel;
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return null;
    }

    static Wheel OpenPath(string path)
    {
        // read + write, shared with the game and G HUB
        SafeFileHandle handle = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        IntPtr parsed;
        if (!HidD_GetPreparsedData(handle, out parsed)) { handle.Dispose(); return null; }
        var caps = new ushort[32];
        HidP_GetCaps(parsed, caps);
        HidD_FreePreparsedData(parsed);
        int outputLength = caps[3];
        if (outputLength < 8) { handle.Dispose(); return null; }
        return new Wheel(new FileStream(handle, FileAccess.Write, 1), outputLength);
    }

    public void SetLeds(int mask)
    {
        var report = new byte[reportLength];
        report[1] = 0xf8; report[2] = 0x12; report[3] = (byte)mask; report[7] = 0x01;
        stream.Write(report, 0, report.Length);
        stream.Flush();
    }

    public void Dispose() { try { stream.Dispose(); } catch (IOException) { } }

    [StructLayout(LayoutKind.Sequential)]
    struct InterfaceData { public int Size; public Guid Class; public int Flags; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct InterfaceDetail { public int Size; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 1024)] public string Path; }

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr data, [Out] ushort[] caps);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(ref Guid guid, string enumerator, IntPtr parent, int flags);
    [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr device, ref Guid guid, int index, ref InterfaceData data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref InterfaceData data, ref InterfaceDetail detail, int size, IntPtr needed, IntPtr info);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
}

// A running program with a window, as shown in the picker.
sealed class GameProcess
{
    public readonly int Id;
    readonly string text;

    GameProcess(Process p) { Id = p.Id; text = p.ProcessName + "  –  " + p.MainWindowTitle; }

    public override string ToString() { return text; }

    public bool IsRunning()
    {
        try { using (Process.GetProcessById(Id)) return true; }
        catch (ArgumentException) { return false; }
    }

    // Lists programs that have a window and whose name starts with the prefix.
    public static List<GameProcess> Find(string prefix)
    {
        var found = new List<GameProcess>();
        int self = Process.GetCurrentProcess().Id;
        foreach (Process p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    if (p.Id != self && p.ProcessName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && p.MainWindowTitle != "")
                        found.Add(new GameProcess(p));
                }
                catch (InvalidOperationException) { } // it closed while we were looking
            }
        found.Sort((a, b) => string.Compare(a.text, b.text, StringComparison.OrdinalIgnoreCase));
        return found;
    }
}

sealed class MainForm : Form
{
    static readonly Color[] LedColors = { Color.LimeGreen, Color.LimeGreen, Color.Orange, Color.Orange, Color.Red };

    readonly UdpClient udp;
    readonly Thread worker;
    volatile bool stopping, wheelFound, gameRunning, gameLive;
    volatile float rpm, maxRpm;
    volatile int mask;

    readonly Label rpmLabel = new Label(), wheelLabel = new Label(), gameLabel = new Label();
    readonly PictureBox ledPanel = new PictureBox(); // draws without flicker, unlike Panel
    readonly ComboBox picker = new ComboBox();

    public MainForm(UdpClient udp)
    {
        this.udp = udp;
        udp.Client.ReceiveTimeout = 100;

        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "RPM Lights";
        ClientSize = new Size(420, 275);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(24, 24, 28);
        ForeColor = Color.White;
        DoubleBuffered = true;

        ledPanel.SetBounds(20, 20, 380, 40);
        ledPanel.Paint += PaintLeds;
        rpmLabel.SetBounds(20, 70, 380, 70);
        rpmLabel.Font = new Font("Segoe UI", 30, FontStyle.Bold);
        rpmLabel.TextAlign = ContentAlignment.MiddleCenter;
        var pickerLabel = new Label { Text = "Game:", Font = new Font("Segoe UI", 10) };
        pickerLabel.SetBounds(20, 158, 55, 25);
        picker.SetBounds(80, 155, 320, 25);
        picker.DropDownStyle = ComboBoxStyle.DropDownList;
        picker.AccessibleName = "Game process";
        picker.DropDown += delegate { ListProcesses(); };
        wheelLabel.SetBounds(20, 200, 380, 25);
        gameLabel.SetBounds(20, 230, 380, 25);
        wheelLabel.Font = gameLabel.Font = new Font("Segoe UI", 10);
        Controls.AddRange(new Control[] { ledPanel, rpmLabel, pickerLabel, picker, wheelLabel, gameLabel });

        var timer = new System.Windows.Forms.Timer { Interval = 33 };
        timer.Tick += delegate { ShowState(); };
        timer.Start();
        var processTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        processTimer.Tick += delegate { CheckProcess(); };
        processTimer.Start();
        picker.SelectedIndexChanged += delegate { gameRunning = picker.SelectedItem != null; };
        CheckProcess();
        ShowState();

        worker = new Thread(Work) { IsBackground = true };
        worker.Start();
        FormClosed += delegate { stopping = true; worker.Join(1000); }; // lets the worker turn the LEDs off
    }

    // Keeps the chosen process while it runs, otherwise looks for BeamNG or ETS2.
    void CheckProcess()
    {
        if (picker.DroppedDown) return;
        var chosen = (GameProcess)picker.SelectedItem;
        if (chosen != null && chosen.IsRunning()) return;
        picker.Items.Clear();
        gameRunning = false;
        List<GameProcess> games = GameProcess.Find("eurotrucks2");
        games.AddRange(GameProcess.Find("BeamNG.drive"));
        if (games.Count == 0) return;
        picker.Items.AddRange(games.ToArray());
        picker.SelectedIndex = games.Count - 1; // the game (BeamNG.drive.x64) sorts after its launcher
    }

    void ListProcesses()
    {
        var chosen = (GameProcess)picker.SelectedItem;
        List<GameProcess> all = GameProcess.Find("");
        picker.Items.Clear();
        picker.Items.AddRange(all.ToArray());
        picker.SelectedIndex = chosen == null ? -1 : all.FindIndex(p => p.Id == chosen.Id);
        gameRunning = picker.SelectedItem != null;
    }

    void ShowState()
    {
        rpmLabel.Text = gameLive ? rpm.ToString("0") + (maxRpm > 0 ? " / " + maxRpm.ToString("0") : "") : "– RPM";
        wheelLabel.Text = wheelFound ? "✔  Wheel connected" : "✖  G29 not found – plug it in";
        wheelLabel.ForeColor = wheelFound ? Color.LightGreen : Color.Salmon;
        gameLabel.Text = gameLive ? "✔  Getting RPM from the game"
            : gameRunning ? "…  Game is open, no RPM yet – start driving"
            : "…  Start BeamNG or ETS2, or pick it above";
        gameLabel.ForeColor = gameLive ? Color.LightGreen : Color.Khaki;
        ledPanel.Invalidate();
    }

    // Ten LEDs that fill from the outside in, like on the wheel.
    void PaintLeds(object sender, PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float cell = ledPanel.Width / 10f, size = Math.Min(cell, ledPanel.Height) * 0.7f;
        for (int i = 0; i < 10; i++)
        {
            int led = i < 5 ? i : 9 - i;
            Color color = (mask & 1 << led) != 0 ? LedColors[led] : Color.FromArgb(55, 55, 62);
            using (var brush = new SolidBrush(color))
                e.Graphics.FillEllipse(brush, i * cell + (cell - size) / 2, (ledPanel.Height - size) / 2, size, size);
        }
    }

    void Work()
    {
        Wheel wheel = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long nextSearch = 0, lastPacket = -10000, lastWrite = 0;
        int written = -1;
        long absStart = 0, absLast = -10000;
        int signals = 0;
        bool engineOn = true; // so joining a car that already runs does not count as a start
        long offSince = 0, engineStart = -1;
        while (!stopping)
        {
            try
            {
                var from = new IPEndPoint(IPAddress.Any, 0);
                byte[] packet = udp.Receive(ref from);
                if (packet.Length >= 8)
                {
                    rpm = BitConverter.ToSingle(packet, 0);
                    maxRpm = BitConverter.ToSingle(packet, 4);
                    lastPacket = clock.ElapsedMilliseconds;
                    signals = packet.Length >= 16 ? (int)BitConverter.ToSingle(packet, 12) : 0;
                    bool on = (signals & 8) != 0;
                    if (on && !engineOn && lastPacket - offSince >= Lights.MinOffMs) engineStart = lastPacket;
                    if (!on && engineOn) offSince = lastPacket;
                    if (!on) engineStart = -1;
                    engineOn = on;
                    if (packet.Length >= 12 && BitConverter.ToSingle(packet, 8) > 0) // the first mod version sent no ABS
                    {
                        if (lastPacket - absLast > Lights.AbsHoldMs) absStart = lastPacket;
                        absLast = lastPacket;
                    }
                }
            }
            catch (SocketException) { } // nothing arrived within the timeout

            long now = clock.ElapsedMilliseconds;
            gameLive = gameRunning && now - lastPacket < 1000;
            mask = gameLive ? Lights.Mask(rpm, maxRpm, now - absLast <= Lights.AbsHoldMs ? now - absStart : -1, signals, now, engineStart < 0 ? -1 : now - engineStart) : 0;

            if (wheel == null && now >= nextSearch)
            {
                wheel = Wheel.Open();
                wheelFound = wheel != null;
                written = -1;
                nextSearch = now + 2000;
            }
            // resend now and then, in case G HUB or the game changed the LEDs
            if (wheel != null && (mask != written || now - lastWrite > 500))
            {
                try { wheel.SetLeds(mask); written = mask; lastWrite = now; }
                catch (IOException) { wheel.Dispose(); wheel = null; wheelFound = false; } // unplugged: search again
            }
        }
        if (wheel != null)
        {
            try { wheel.SetLeds(0); } catch (IOException) { }
            wheel.Dispose();
        }
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--test") return Lights.SelfCheck() ? 0 : 1;

        SetProcessDPIAware();
        Application.EnableVisualStyles();
        UdpClient udp;
        try { udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, Lights.Port)); }
        catch (SocketException)
        {
            MessageBox.Show("RPM Lights is already running. Close the other window first.", "RPM Lights");
            return 1;
        }
        Application.Run(new MainForm(udp));
        return 0;
    }
}
