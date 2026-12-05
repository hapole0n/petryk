#requires -Version 5.1
<#
.SYNOPSIS
  Dumps the Windows 11 taskbar of the primary monitor in PHYSICAL pixels.

.DESCRIPTION
  Read-only reconnaissance (changes no settings):
    taskbar_uia_dump.txt    - full UIA raw-view subtree of Shell_TrayWnd
    taskbar_win32_tree.txt  - Win32 child window tree of Shell_TrayWnd (+ Shell_SecondaryTrayWnd)
                              and visible top-level windows that intersect the taskbar
    taskbar_now.png         - screenshot of the taskbar strip (physical px)
    taskbar_now_marked.png  - same, with Widgets (yellow), Start (green) and the free gap (red) outlined
    taskbar_summary.txt     - DPI context, taskbar rect, Widgets/Start rects, gap, hit tests
  The process is switched to per-monitor DPI awareness v2 BEFORE any UIA/Win32 call,
  so every rectangle is in physical pixels.

.PARAMETER Probe
  Also shows, for a few seconds, an off-screen non-activating window with its own taskbar
  button (no focus change) and measures how far the centered icons shift.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\recon\Dump-TaskbarUia.ps1 -Probe
#>
[CmdletBinding()]
param(
    [string]$OutDir,
    [int]$MaxDepth = 40,
    [int]$MaxNodes = 5000,
    [switch]$Probe
)
$ErrorActionPreference = 'Stop'
# $PSScriptRoot is empty inside param() defaults under powershell -File on 5.1.
if (-not $OutDir) { $OutDir = Join-Path $PSScriptRoot '..\..\docs\recon' }

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase, System.Drawing, System.Windows.Forms
Add-Type -ReferencedAssemblies UIAutomationClient, UIAutomationTypes, WindowsBase, System.Drawing, System.Windows.Forms -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

public class UiaNode
{
    public int Depth;
    public string ControlType, Name, AutomationId, ClassName, FrameworkId;
    public System.Windows.Rect Rect;
    public bool Offscreen;
    public long Hwnd;
    public int Pid;
    public AutomationElement Element;
}

// Off-screen window that gets a taskbar button but never takes focus.
public class ProbeForm : System.Windows.Forms.Form
{
    protected override bool ShowWithoutActivation { get { return true; } }
}

public static class TbRecon
{
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uCallbackMessage; public uint uEdge; public RECT rc; public IntPtr lParam; }
    public delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll", SetLastError = true)] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] static extern IntPtr GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")] static extern int GetAwarenessFromDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] static extern bool AreDpiAwarenessContextsEqual(IntPtr a, IntPtr b);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int n);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
    [DllImport("shell32.dll")] static extern IntPtr SHAppBarMessage(uint msg, ref APPBARDATA d);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern int SetCurrentProcessExplicitAppUserModelID(string id);

    static readonly IntPtr PMv2 = new IntPtr(-4); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2

    // Must run before any UIA/Win32 coordinate call. Returns what was actually applied.
    public static string EnableDpi()
    {
        bool ok = SetProcessDpiAwarenessContext(PMv2);
        int err = ok ? 0 : Marshal.GetLastWin32Error();
        string thread = EnsureThreadDpi();
        return string.Format("SetProcessDpiAwarenessContext(PER_MONITOR_AWARE_V2) = {0} (GetLastError {1}); thread context = {2}", ok, err, thread);
    }

    // Per-thread fallback in case the process-wide call was refused (e.g. awareness already set by a manifest).
    public static string EnsureThreadDpi()
    {
        IntPtr c = GetThreadDpiAwarenessContext();
        if (!AreDpiAwarenessContextsEqual(c, PMv2)) { SetThreadDpiAwarenessContext(PMv2); c = GetThreadDpiAwarenessContext(); }
        if (AreDpiAwarenessContextsEqual(c, PMv2)) return "PER_MONITOR_AWARE_V2";
        switch (GetAwarenessFromDpiAwarenessContext(c)) { case 0: return "UNAWARE"; case 1: return "SYSTEM_AWARE"; case 2: return "PER_MONITOR_AWARE(V1)"; default: return "INVALID"; }
    }

    public static RECT WindowRect(IntPtr h) { RECT r; GetWindowRect(h, out r); return r; }

    public static string Cls(IntPtr h) { var sb = new StringBuilder(256); GetClassName(h, sb, 256); return sb.ToString(); }
    static string Txt(IntPtr h) { var sb = new StringBuilder(256); GetWindowText(h, sb, 256); return sb.ToString(); }

    static readonly Dictionary<uint, string> procNames = new Dictionary<uint, string>();
    static string ProcName(uint pid)
    {
        string n;
        if (procNames.TryGetValue(pid, out n)) return n;
        try { n = Process.GetProcessById((int)pid).ProcessName; } catch (Exception) { n = "?"; }
        procNames[pid] = n;
        return n;
    }

    static string Flags(int v, int[] bits, string[] names)
    {
        var parts = new List<string>();
        for (int i = 0; i < bits.Length; i++) if ((v & bits[i]) != 0) parts.Add(names[i]);
        return string.Join("|", parts.ToArray());
    }
    static string StyleFlags(int s)
    {
        return Flags(s, new[] { unchecked((int)0x80000000), 0x40000000, 0x10000000, 0x08000000, 0x04000000, 0x02000000, 0x00C00000 },
                        new[] { "POPUP", "CHILD", "VISIBLE", "DISABLED", "CLIPSIBLINGS", "CLIPCHILDREN", "CAPTION" });
    }
    static string ExFlags(int s)
    {
        return Flags(s, new[] { 0x8, 0x20, 0x80, 0x40000, 0x80000, 0x200000, 0x2000000, 0x8000000 },
                        new[] { "TOPMOST", "TRANSPARENT", "TOOLWINDOW", "APPWINDOW", "LAYERED", "NOREDIRECTIONBITMAP", "COMPOSITED", "NOACTIVATE" });
    }

    public static string DescribeHwnd(IntPtr h, int depth)
    {
        RECT r = WindowRect(h);
        int st = GetWindowLong(h, -16), ex = GetWindowLong(h, -20);
        uint pid; GetWindowThreadProcessId(h, out pid);
        return string.Format("{0}0x{1:X} class=\"{2}\" text=\"{3}\" rect=({4},{5},{6},{7}) {8}x{9} visible={10} style=0x{11:X8}[{12}] exstyle=0x{13:X8}[{14}] pid={15}({16})",
            new string(' ', depth * 2), h.ToInt64(), Cls(h), Txt(h), r.L, r.T, r.R, r.B, r.R - r.L, r.B - r.T,
            IsWindowVisible(h), st, StyleFlags(st), ex, ExFlags(ex), pid, ProcName(pid));
    }

    // Win32 child tree: EnumChildWindows per level, keeping only direct children.
    public static string Win32Tree(IntPtr root)
    {
        EnsureThreadDpi();
        var sb = new StringBuilder();
        sb.AppendLine(DescribeHwnd(root, 0));
        WalkHwnd(root, 1, sb);
        return sb.ToString();
    }
    static void WalkHwnd(IntPtr parent, int depth, StringBuilder sb)
    {
        var kids = new List<IntPtr>();
        EnumChildWindows(parent, delegate(IntPtr h, IntPtr l) { if (GetAncestor(h, 1) == parent) kids.Add(h); return true; }, IntPtr.Zero);
        foreach (IntPtr h in kids) { sb.AppendLine(DescribeHwnd(h, depth)); WalkHwnd(h, depth + 1, sb); }
    }

    public static List<IntPtr> TopLevelByClass(string cls)
    {
        var list = new List<IntPtr>();
        IntPtr h = IntPtr.Zero;
        while ((h = FindWindowEx(IntPtr.Zero, h, cls, null)) != IntPtr.Zero) list.Add(h);
        return list;
    }

    static bool Intersects(RECT a, RECT b) { return a.L < b.R && b.L < a.R && a.T < b.B && b.T < a.B; }

    // Visible top-level windows (EnumWindows = Z order, top first) whose DWM frame intersects `area`.
    // Uncloaked hits are added to `hits` when it is not null.
    public static string WindowsOver(RECT area, RECT gap, List<IntPtr> hits)
    {
        EnsureThreadDpi();
        var sb = new StringBuilder();
        int z = 0;
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            z++;
            if (!IsWindowVisible(h)) return true;
            RECT r;
            if (DwmGetWindowAttribute(h, 9 /*EXTENDED_FRAME_BOUNDS*/, out r, 16) != 0) r = WindowRect(h);
            if (!Intersects(r, area)) return true;
            int cloaked; if (DwmGetWindowAttribute(h, 14 /*CLOAKED*/, out cloaked, 4) != 0) cloaked = 0;
            if (hits != null && cloaked == 0) hits.Add(h);
            int ex = GetWindowLong(h, -20);
            uint pid; GetWindowThreadProcessId(h, out pid);
            string t = Txt(h); if (t.Length > 60) t = t.Substring(0, 60) + "...";
            sb.AppendLine(string.Format("z={0,-4} 0x{1:X} class=\"{2}\" proc={3}({4}) frame=({5},{6},{7},{8}) cloaked={9} overGap={10} exstyle=[{11}] title=\"{12}\"",
                z, h.ToInt64(), Cls(h), ProcName(pid), pid, r.L, r.T, r.R, r.B, cloaked, Intersects(r, gap) && cloaked == 0, ExFlags(ex), t));
            return true;
        }, IntPtr.Zero);
        return sb.ToString();
    }

    // Which HWND (and its root/process) is hit at a screen point.
    public static string HitTest(int x, int y)
    {
        EnsureThreadDpi();
        POINT p; p.X = x; p.Y = y;
        IntPtr h = WindowFromPoint(p);
        IntPtr root = GetAncestor(h, 2 /*GA_ROOT*/);
        uint pid; GetWindowThreadProcessId(h, out pid);
        string uia = "";
        try
        {
            var e = AutomationElement.FromPoint(new System.Windows.Point(x, y));
            uia = string.Format("uia=[{0}] \"{1}\" id=\"{2}\" class=\"{3}\"", e.Current.ControlType.ProgrammaticName.Replace("ControlType.", ""), e.Current.Name, e.Current.AutomationId, e.Current.ClassName);
        }
        catch (Exception ex) { uia = "uia=<" + ex.GetType().Name + ">"; }
        return string.Format("({0},{1}) -> hwnd 0x{2:X} class=\"{3}\" root=0x{4:X} \"{5}\" proc={6} {7}", x, y, h.ToInt64(), Cls(h), root.ToInt64(), Cls(root), ProcName(pid), uia);
    }

    public static string AppBarState()
    {
        var d = new APPBARDATA(); d.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
        int s = SHAppBarMessage(4 /*ABM_GETSTATE*/, ref d).ToInt32();
        SHAppBarMessage(5 /*ABM_GETTASKBARPOS*/, ref d);
        return string.Format("ABM_GETSTATE=0x{0:X} (autohide={1}, alwaysOnTop={2}); ABM_GETTASKBARPOS edge={3} rc=({4},{5},{6},{7})",
            s, (s & 1) != 0, (s & 2) != 0, d.uEdge, d.rc.L, d.rc.T, d.rc.R, d.rc.B);
    }

    // ---------- UIA ----------
    static object P(AutomationElement e, AutomationProperty p)
    {
        try { return e.GetCurrentPropertyValue(p); } catch (Exception) { return null; }
    }

    public static UiaNode Read(AutomationElement e, int depth)
    {
        var n = new UiaNode();
        n.Depth = depth; n.Element = e;
        var ct = P(e, AutomationElement.ControlTypeProperty) as ControlType;
        n.ControlType = ct == null ? "?" : ct.ProgrammaticName.Replace("ControlType.", "");
        n.Name = P(e, AutomationElement.NameProperty) as string ?? "";
        n.AutomationId = P(e, AutomationElement.AutomationIdProperty) as string ?? "";
        n.ClassName = P(e, AutomationElement.ClassNameProperty) as string ?? "";
        n.FrameworkId = P(e, AutomationElement.FrameworkIdProperty) as string ?? "";
        object r = P(e, AutomationElement.BoundingRectangleProperty);
        n.Rect = r is System.Windows.Rect ? (System.Windows.Rect)r : System.Windows.Rect.Empty;
        object off = P(e, AutomationElement.IsOffscreenProperty);
        n.Offscreen = off is bool && (bool)off;
        object hw = P(e, AutomationElement.NativeWindowHandleProperty);
        n.Hwnd = hw is int ? (int)hw : 0;
        object pid = P(e, AutomationElement.ProcessIdProperty);
        n.Pid = pid is int ? (int)pid : 0;
        return n;
    }

    public static List<UiaNode> DumpUia(IntPtr root, int maxDepth, int maxNodes)
    {
        EnsureThreadDpi();
        var acc = new List<UiaNode>();
        Walk(AutomationElement.FromHandle(root), 0, maxDepth, maxNodes, acc);
        return acc;
    }

    static void Walk(AutomationElement e, int depth, int maxDepth, int maxNodes, List<UiaNode> acc)
    {
        if (acc.Count >= maxNodes) return;
        acc.Add(Read(e, depth));
        if (depth >= maxDepth) return;
        var w = TreeWalker.RawViewWalker;
        AutomationElement c = null;
        try { c = w.GetFirstChild(e); } catch (Exception) { }
        while (c != null && acc.Count < maxNodes)
        {
            Walk(c, depth + 1, maxDepth, maxNodes, acc);
            try { c = w.GetNextSibling(c); } catch (Exception) { c = null; }
        }
    }

    public static string RectStr(System.Windows.Rect r)
    {
        if (r.IsEmpty) return "rect=empty";
        return string.Format("rect=({0:0.##},{1:0.##},{2:0.##},{3:0.##}) {4:0.##}x{5:0.##}", r.Left, r.Top, r.Right, r.Bottom, r.Width, r.Height);
    }

    public static string Line(UiaNode n)
    {
        return string.Format("{0}[{1}] \"{2}\" id=\"{3}\" class=\"{4}\" fw=\"{5}\" {6} offscreen={7}{8} pid={9}",
            new string(' ', n.Depth * 2), n.ControlType, n.Name.Replace("\r", " ").Replace("\n", " "), n.AutomationId, n.ClassName, n.FrameworkId,
            RectStr(n.Rect), n.Offscreen, n.Hwnd != 0 ? string.Format(" hwnd=0x{0:X}", n.Hwnd) : "", n.Pid);
    }

    // Live re-read of an element's rectangle (physical px).
    public static System.Windows.Rect LiveRect(AutomationElement e)
    {
        EnsureThreadDpi();
        object r = P(e, AutomationElement.BoundingRectangleProperty);
        return r is System.Windows.Rect ? (System.Windows.Rect)r : System.Windows.Rect.Empty;
    }

    // ---------- screenshot ----------
    public static void Capture(RECT area, string path, string markedPath, RECT[] marks, Color[] colors)
    {
        EnsureThreadDpi();
        using (var bmp = new Bitmap(area.R - area.L, area.B - area.T, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(area.L, area.T, 0, 0, bmp.Size);
            bmp.Save(path, ImageFormat.Png);
            using (var g = Graphics.FromImage(bmp))
                for (int i = 0; i < marks.Length; i++)
                    using (var pen = new Pen(colors[i], 2))
                        g.DrawRectangle(pen, marks[i].L - area.L + 1, marks[i].T - area.T + 1, marks[i].R - marks[i].L - 2, marks[i].B - marks[i].T - 2);
            bmp.Save(markedPath, ImageFormat.Png);
        }
    }
}
'@

# 1) DPI first - nothing above touched coordinates.
$dpiInfo = [TbRecon]::EnableDpi()

$null = New-Item -ItemType Directory -Force -Path $OutDir
$OutDir = (Resolve-Path $OutDir).Path
$utf8 = New-Object System.Text.UTF8Encoding($false)
function Save-Text([string]$name, [string]$text) { [IO.File]::WriteAllText((Join-Path $OutDir $name), $text, $utf8) }
function RectOf($r) { $o = New-Object TbRecon+RECT; $o.L = [int][math]::Round($r.Left); $o.T = [int][math]::Round($r.Top); $o.R = [int][math]::Round($r.Right); $o.B = [int][math]::Round($r.Bottom); $o }
function Fmt($r) { '({0},{1},{2},{3}) {4}x{5}' -f $r.L, $r.T, $r.R, $r.B, ($r.R - $r.L), ($r.B - $r.T) }

$tray = [TbRecon]::FindWindow('Shell_TrayWnd', [NullString]::Value)
if ($tray -eq [IntPtr]::Zero) { throw 'Shell_TrayWnd not found (explorer not running?)' }
$trayRect = [TbRecon]::WindowRect($tray)
$stamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'
$os = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$adv = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced'
$header = @(
    "# generated $stamp by tools/recon/Dump-TaskbarUia.ps1",
    "# OS: $($os.ProductName) $($os.DisplayVersion) build $($os.CurrentBuild).$($os.UBR)",
    "# DPI: $dpiInfo; GetDpiForWindow(Shell_TrayWnd) = $([TbRecon]::GetDpiForWindow($tray))",
    "# Shell_TrayWnd 0x$('{0:X}' -f $tray.ToInt64()) rect $(Fmt $trayRect)",
    "# Primary screen (physical): $([System.Windows.Forms.Screen]::PrimaryScreen.Bounds); work area $([System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea)",
    "# HKCU Explorer\Advanced: TaskbarAl=$($adv.TaskbarAl) TaskbarDa=$($adv.TaskbarDa) ShowTaskViewButton=$($adv.ShowTaskViewButton) SearchboxTaskbarMode=$($adv.SearchboxTaskbarMode) TaskbarGlomLevel=$($adv.TaskbarGlomLevel)",
    "# $([TbRecon]::AppBarState())",
    ""
) -join "`r`n"

function Get-Children($list, $parent) {
    for ($i = $list.IndexOf($parent) + 1; $i -lt $list.Count -and $list[$i].Depth -gt $parent.Depth; $i++) {
        if ($list[$i].Depth -eq $parent.Depth + 1) { $list[$i] }
    }
}
# Nearest HWND-backed ancestor (or self) of a node in a flat pre-order list.
function Get-HostHwnd($list, $node) {
    $d = $node.Depth + 1
    for ($i = $list.IndexOf($node); $i -ge 0; $i--) {
        if ($list[$i].Depth -lt $d) { if ($list[$i].Hwnd) { return [IntPtr][long]$list[$i].Hwnd }; $d = $list[$i].Depth }
    }
    [IntPtr]::Zero
}
function NodeStr($n) { '[{0}] "{1}" id="{2}" class="{3}" {4}' -f $n.ControlType, $n.Name, $n.AutomationId, $n.ClassName, [TbRecon]::RectStr($n.Rect) }
function Wait-RectSettled($el, $from, [int]$timeoutMs) {
    # Poll (pumping messages for the probe window) until the rect moved away from $from and held still for 3 reads.
    $sw = [Diagnostics.Stopwatch]::StartNew(); $last = $from; $stable = 0
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        [System.Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 100
        $r = [TbRecon]::LiveRect($el)
        if ($r -ne $from -and $r -eq $last) { if (++$stable -ge 3) { return $r } } else { $stable = 0 }
        $last = $r
    }
    $last
}

# 2) UIA raw tree of Shell_TrayWnd.
$sw = [Diagnostics.Stopwatch]::StartNew()
$nodes = [TbRecon]::DumpUia($tray, $MaxDepth, $MaxNodes)
$uiaMs = $sw.ElapsedMilliseconds
# Self-check: UIA and Win32 must agree on the taskbar rect, otherwise coordinates are DPI-virtualized.
if ((Fmt (RectOf $nodes[0].Rect)) -ne (Fmt $trayRect) -or $dpiInfo -notmatch 'thread context = PER_MONITOR_AWARE_V2') {
    Write-Warning "Coordinates may be DPI-virtualized: UIA $(Fmt (RectOf $nodes[0].Rect)) vs Win32 $(Fmt $trayRect); $dpiInfo"
}

# 3) Other uncloaked top-level windows over the taskbar (a weather/Widgets button could be one), with their UIA trees.
$hits = New-Object 'System.Collections.Generic.List[IntPtr]'
$null = [TbRecon]::WindowsOver($trayRect, $trayRect, $hits)
$foreign = @($hits | Where-Object { $_ -ne $tray -and [TbRecon]::Cls($_) -notin 'Progman', 'WorkerW' })
$otherNodes = @{}
foreach ($h in $foreign) { $otherNodes[$h] = [TbRecon]::DumpUia($h, 12, 500) }

# 4) Gap geometry. Ids were read from this machine's dump (build 26100), not guessed:
#    Start = AutomationId "StartButton"; centered icons = children of AutomationId "TaskbarFrameRepeater".
$start = $nodes | Where-Object { $_.AutomationId -eq 'StartButton' } | Select-Object -First 1
$repeater = $nodes | Where-Object { $_.AutomationId -eq 'TaskbarFrameRepeater' } | Select-Object -First 1
$centered = @(if ($repeater) { Get-Children $nodes $repeater | Where-Object { -not $_.Rect.IsEmpty } | Sort-Object { $_.Rect.Left } })
$first = if ($centered.Count) { $centered[0] } else { $start }
if (-not $first) { throw 'Neither TaskbarFrameRepeater children nor StartButton found - inspect taskbar_uia_dump.txt' }
# Left obstacle = anything visible on the taskbar strip that ends left of the first centered element
# (no Widgets id is assumed: the button is off on this machine right now, so its id could not be read).
$half = ($trayRect.R - $trayRect.L) / 2
$isLeftThing = { param($n) -not $n.Rect.IsEmpty -and -not $n.Offscreen -and $n.Rect.Width -gt 0 -and $n.Rect.Width -lt $half -and
    $n.Rect.Right -le $first.Rect.Left -and $n.Rect.Bottom -gt $trayRect.T -and $n.Rect.Top -lt $trayRect.B }
$leftThings = @($nodes | Where-Object { & $isLeftThing $_ } | ForEach-Object { [pscustomobject]@{ Node = $_; HostHwnd = Get-HostHwnd $nodes $_ } })
foreach ($h in $otherNodes.Keys) { $leftThings += @($otherNodes[$h] | Where-Object { & $isLeftThing $_ } | ForEach-Object { [pscustomobject]@{ Node = $_; HostHwnd = $h } }) }
$obstacle = $leftThings | Sort-Object { $_.Node.Rect.Right } | Select-Object -Last 1
$gap = New-Object TbRecon+RECT
$gap.L = if ($obstacle) { [int][math]::Ceiling($obstacle.Node.Rect.Right) } else { $trayRect.L }
$gap.T = $trayRect.T; $gap.B = $trayRect.B
$gap.R = [int][math]::Floor($first.Rect.Left)

# 5) Write UIA dump.
$out = New-Object System.Text.StringBuilder
[void]$out.AppendLine($header + "# UIA raw view (TreeWalker.RawViewWalker), depth cap $MaxDepth, node cap $MaxNodes`: $($nodes.Count) nodes in $uiaMs ms")
[void]$out.AppendLine('# line: [ControlType] "Name" id=AutomationId class=ClassName fw=FrameworkId rect=(L,T,R,B) WxH offscreen [hwnd] pid')
[void]$out.AppendLine("`r`n## Shell_TrayWnd")
foreach ($n in $nodes) { [void]$out.AppendLine([TbRecon]::Line($n)) }
[void]$out.AppendLine("`r`n## Other uncloaked top-level windows over the taskbar: $($foreign.Count)")
foreach ($h in $otherNodes.Keys) { foreach ($n in $otherNodes[$h]) { [void]$out.AppendLine([TbRecon]::Line($n)) } }
Save-Text 'taskbar_uia_dump.txt' $out.ToString()

# 6) Write Win32 trees + windows over the taskbar.
$w32 = New-Object System.Text.StringBuilder
[void]$w32.AppendLine($header)
[void]$w32.AppendLine('## Shell_TrayWnd child tree (EnumChildWindows per level; rect = GetWindowRect, physical px)')
[void]$w32.AppendLine([TbRecon]::Win32Tree($tray))
$secondary = [TbRecon]::TopLevelByClass('Shell_SecondaryTrayWnd')
[void]$w32.AppendLine("## Shell_SecondaryTrayWnd: $($secondary.Count) found")
foreach ($h in $secondary) { [void]$w32.AppendLine([TbRecon]::Win32Tree($h)) }
[void]$w32.AppendLine("`r`n## Visible top-level windows intersecting the taskbar $(Fmt $trayRect) (z = EnumWindows order, 1 = topmost; frame = DWMWA_EXTENDED_FRAME_BOUNDS; overGap = uncloaked and intersects gap $(Fmt $gap))")
[void]$w32.AppendLine([TbRecon]::WindowsOver($trayRect, $gap, $null))
Save-Text 'taskbar_win32_tree.txt' $w32.ToString()

# 7) Summary.
$startWnd = [TbRecon]::FindWindowEx($tray, [IntPtr]::Zero, 'Start', [NullString]::Value)
$notifyWnd = [TbRecon]::FindWindowEx($tray, [IntPtr]::Zero, 'TrayNotifyWnd', [NullString]::Value)
$trayButtons = @($nodes | Where-Object { $_.ClassName -like 'SystemTray.*' -and -not $_.Rect.IsEmpty })
$sw.Restart(); for ($i = 0; $i -lt 20; $i++) { $null = [TbRecon]::LiveRect($first.Element) }; $liveMs = $sw.Elapsed.TotalMilliseconds / 20
$cx = [int](($gap.L + $gap.R) / 2); $cy = [int](($trayRect.T + $trayRect.B) / 2)
$widths = @($centered | ForEach-Object { $_.Rect.Width } | Sort-Object)
$tools = Get-Process -Name TrafficMonitor, TaskbarX, Windhawk, RoundedTB, TranslucentTB, Rainmeter, SmartTaskbar, 'StartAllBack*', 'ExplorerPatcher*', TaskbarQuota, pinch, '*ClaudeUsage*', '*claude-usage*' -ErrorAction SilentlyContinue
$sum = New-Object System.Collections.Generic.List[string]
$sum.Add($header)
$sum.Add("Taskbar (Shell_TrayWnd)       : $(Fmt $trayRect); secondary taskbars: $($secondary.Count)")
$sum.Add("StartButton                   : $(if ($start) { NodeStr $start } else { 'NOT FOUND' })")
$sum.Add("First centered element        : $(NodeStr $first)")
$sum.Add("Centered group                : $($centered.Count) elements, left=$($first.Rect.Left) right=$(if ($centered.Count) { $centered[-1].Rect.Right }) (group center $(if ($centered.Count) { ($first.Rect.Left + $centered[-1].Rect.Right) / 2 }), screen center $(($trayRect.L + $trayRect.R) / 2)); median width $(if ($widths.Count) { $widths[[int]($widths.Count / 2)] }) px")
$sum.Add("Win32 'Start' child (hidden)  : $(if ($startWnd -ne [IntPtr]::Zero) { Fmt ([TbRecon]::WindowRect($startWnd)) } else { 'absent' })  <- compare with StartButton")
$sum.Add("System tray left edge         : UIA $(if ($trayButtons) { ($trayButtons | ForEach-Object { $_.Rect.Left } | Measure-Object -Minimum).Minimum }); Win32 TrayNotifyWnd $(if ($notifyWnd -ne [IntPtr]::Zero) { Fmt ([TbRecon]::WindowRect($notifyWnd)) })")
$sum.Add("Left-side elements (Widgets?) : $(if ($leftThings.Count) { '' } else { "none - no element left of the first centered one (TaskbarDa=$($adv.TaskbarDa))" })")
foreach ($t in $leftThings) { $sum.Add("    $(NodeStr $t.Node) host=0x$('{0:X}' -f $t.HostHwnd.ToInt64()) `"$([TbRecon]::Cls($t.HostHwnd))`" toplevel=$($otherNodes.ContainsKey($t.HostHwnd))") }
$sum.Add("FREE GAP                      : $(Fmt $gap)  (left = $(if ($obstacle) { 'right edge of ' + $obstacle.Node.AutomationId + ' ' + $obstacle.Node.Name } else { 'taskbar left edge' }), right = left edge of $($first.AutomationId))")
$sum.Add("Hit test gap center           : $([TbRecon]::HitTest($cx, $cy))")
$sum.Add("Hit test Start center         : $([TbRecon]::HitTest([int](($first.Rect.Left + $first.Rect.Right) / 2), $cy))")
$sum.Add("Hit test x=80 (weather spot)  : $([TbRecon]::HitTest(80, $cy))")
$sum.Add("Foreign windows over taskbar  : $($foreign.Count) uncloaked (besides Shell_TrayWnd and the desktop)")
$sum.Add("Known taskbar tools running   : $(if ($tools) { ($tools | ForEach-Object { $_.ProcessName }) -join ', ' } else { 'none' })")
$sum.Add("UIA cost                      : full tree $uiaMs ms (incl. UIA init); live re-read of one BoundingRectangle $('{0:0.00}' -f $liveMs) ms avg")

# 8) Screenshot (physical px) + marked copy: Start = green, left obstacle = yellow, gap = red.
$marks = @((RectOf $first.Rect)); $colors = @([System.Drawing.Color]::Lime)
if ($obstacle) { $marks += RectOf $obstacle.Node.Rect; $colors += [System.Drawing.Color]::Yellow }
$marks += $gap; $colors += [System.Drawing.Color]::Red
[TbRecon]::Capture($trayRect, (Join-Path $OutDir 'taskbar_now.png'), (Join-Path $OutDir 'taskbar_now_marked.png'), [TbRecon+RECT[]]$marks, [System.Drawing.Color[]]$colors)

# 9) Probe: one extra taskbar button, no activation, window placed off-screen.
if ($Probe) {
    [void][TbRecon]::SetCurrentProcessExplicitAppUserModelID('ClaudePetryk.Recon.Probe') # own taskbar group, so it is not merged into an existing button
    $before = [TbRecon]::LiveRect($first.Element)
    $form = New-Object ProbeForm
    $form.Text = 'ClaudePetryk recon probe'
    $form.StartPosition = 'Manual'
    $form.Location = New-Object System.Drawing.Point(-20000, -20000)
    $form.Size = New-Object System.Drawing.Size(160, 80)
    try {
        $form.Show()
        $with = Wait-RectSettled $first.Element $before 5000
        $startWndWith = if ($startWnd -ne [IntPtr]::Zero) { Fmt ([TbRecon]::WindowRect($startWnd)) }
        $probeNodes = [TbRecon]::DumpUia($tray, $MaxDepth, $MaxNodes)
        $probeRep = $probeNodes | Where-Object { $_.AutomationId -eq 'TaskbarFrameRepeater' } | Select-Object -First 1
        $probeKids = @(if ($probeRep) { Get-Children $probeNodes $probeRep })
        $probeBtn = $probeKids | Where-Object { $_.AutomationId -like '*ClaudePetryk*' } | Select-Object -First 1
    } finally { $form.Close(); $form.Dispose() }
    $after = Wait-RectSettled $first.Element $with 5000
    $sum.Add("PROBE +1 button               : first centered left $($before.Left) -> $($with.Left) (shift $($with.Left - $before.Left) px), group $($centered.Count) -> $($probeKids.Count) elements; Win32 'Start' child then $startWndWith")
    $sum.Add("    probe button              : $(if ($probeBtn) { NodeStr $probeBtn } else { 'not found' })")
    $sum.Add("    after closing             : first centered left $($after.Left) (restored=$($after -eq $before))")
}
Save-Text 'taskbar_summary.txt' (($sum -join "`r`n") + "`r`n")

$sum | Select-Object -Skip 1
"Output: $OutDir"
