using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WERandom;

public class WindowsPlatform : IPlatform
{
	private struct LASTINPUTINFO
	{
		public uint cbSize;

		public uint dwTime;
	}

	private struct RECT
	{
		public int Left;

		public int Top;

		public int Right;

		public int Bottom;
	}

	private struct MONITORINFO
	{
		public int cbSize;

		public RECT rcMonitor;

		public RECT rcWork;

		public uint dwFlags;
	}

	public static string LastFullscreenInfo = "";

	public bool IsWallpaperEngineRunning()
	{
		return WeLiveQuery.IsWallpaperEngineRunning();
	}

	public int MonitorCount()
	{
		try
		{
			return Screen.AllScreens.Length;
		}
		catch
		{
			return 1;
		}
	}

	public void OpenWallpaper(string exe, string projectJson, int monitor)
	{
		bool wasRunning = IsWallpaperEngineRunning();
		ProcessStartInfo processStartInfo = new ProcessStartInfo();
		processStartInfo.FileName = exe;
		processStartInfo.Arguments = "-control openWallpaper -file \"" + projectJson + "\" -monitor " + monitor;
		processStartInfo.UseShellExecute = false;
		processStartInfo.CreateNoWindow = true;
		processStartInfo.WorkingDirectory = Path.GetDirectoryName(exe);
		ProcessStartInfo startInfo = processStartInfo;
		using Process process = Process.Start(startInfo);
		if (process != null && !process.WaitForExit(15000) && wasRunning)
		{
			// Only terminate a timed-out CLI forwarder when a main WE instance was already running
			// and at least one other instance still exists, so we never kill the main WE host.
			try
			{
				string procName = Path.GetFileNameWithoutExtension(exe);
				Process[] same = Process.GetProcessesByName(procName);
				int count = same.Length;
				foreach (Process p in same) { p.Dispose(); }
				if (count > 1)
				{
					process.Kill();
					process.WaitForExit(500);
				}
			}
			catch
			{
			}
		}
	}

	public List<string> SteamLibraries()
	{
		List<string> list = new List<string>();
		string text = null;
		try
		{
			using RegistryKey registryKey = Registry.CurrentUser.OpenSubKey("Software\\Valve\\Steam");
			if (registryKey != null)
			{
				text = registryKey.GetValue("SteamPath") as string;
			}
		}
		catch
		{
		}
		if (string.IsNullOrEmpty(text))
		{
			string[] array = new string[4]
			{
				Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"),
				Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam"),
				"C:\\Steam",
				"D:\\Steam"
			};
			foreach (string text2 in array)
			{
				if (Directory.Exists(text2))
				{
					text = text2;
					break;
				}
			}
		}
		if (string.IsNullOrEmpty(text))
		{
			return list;
		}
		text = text.Replace('/', '\\');
		list.Add(text);
		string path = Path.Combine(text, "steamapps", "libraryfolders.vdf");
		if (File.Exists(path))
		{
			try
			{
				foreach (Match item2 in Regex.Matches(File.ReadAllText(path), "\"path\"\\s+\"([^\"]+)\""))
				{
					string item = item2.Groups[1].Value.Replace("\\\\", "\\");
					if (!list.Contains(item))
					{
						list.Add(item);
					}
				}
			}
			catch
			{
			}
		}
		return list;
	}

	public DateTime Now()
	{
		return DateTime.Now;
	}

	[DllImport("user32.dll")]
	private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

	[DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

	[DllImport("user32.dll")]
	private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

	[DllImport("user32.dll")]
	private static extern IntPtr GetShellWindow();

	[DllImport("user32.dll")]
	private static extern IntPtr GetDesktopWindow();

	[DllImport("user32.dll")]
	private static extern int GetWindowLong(IntPtr hWnd, int index);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);

	public enum OcclusionLevel
	{
		None = 0,
		Maximized = 1,
		Fullscreen = 2
	}

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

	[DllImport("user32.dll")]
	private static extern bool IsWindowVisible(IntPtr hWnd);

	[DllImport("user32.dll")]
	private static extern bool IsIconic(IntPtr hWnd);

	[DllImport("user32.dll")]
	private static extern bool IsZoomed(IntPtr hWnd);

	[DllImport("user32.dll")]
	private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

	[DllImport("user32.dll")]
	private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

	[DllImport("dwmapi.dll")]
	private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

	[DllImport("dwmapi.dll")]
	private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

	private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

	[DllImport("user32.dll")]
	private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

	private static bool IsWindowCloaked(IntPtr hWnd)
	{
		try
		{
			return DwmGetWindowAttribute(hWnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
		}
		catch
		{
			return false;
		}
	}

	private static bool GetAccurateWindowRect(IntPtr hWnd, out RECT rect)
	{
		try
		{
			if (DwmGetWindowAttribute(hWnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out rect, Marshal.SizeOf(typeof(RECT))) == 0
				&& rect.Right > rect.Left && rect.Bottom > rect.Top)
			{
				return true;
			}
		}
		catch
		{
		}
		return GetWindowRect(hWnd, out rect);
	}

	private static bool IsOpaqueOccludingWindow(IntPtr hWnd, IntPtr shellWnd, IntPtr desktopWnd, HashSet<uint> excludedPids, out int style)
	{
		style = 0;
		if (hWnd == IntPtr.Zero || hWnd == shellWnd || hWnd == desktopWnd)
		{
			return false;
		}
		if (!IsWindowVisible(hWnd) || IsIconic(hWnd) || IsWindowCloaked(hWnd))
		{
			return false;
		}
		if (excludedPids != null && excludedPids.Count > 0)
		{
			GetWindowThreadProcessId(hWnd, out uint pid);
			if (excludedPids.Contains(pid))
			{
				return false;
			}
		}
		int exStyle = GetWindowLong(hWnd, -20);
		// Skip tool windows and click-through transparent overlays
		if (((uint)exStyle & 0x80u) != 0 || ((uint)exStyle & 0x20u) != 0)
		{
			return false;
		}
		// Skip transparent / per-pixel layered overlays (e.g. TranslucentTB, eye-care tints, transparent BetterGravity overlays)
		if (((uint)exStyle & 0x80000u) != 0)
		{
			if (!GetLayeredWindowAttributes(hWnd, out _, out byte alpha, out uint flags))
			{
				return false;
			}
			if ((flags & 0x2u) != 0 && alpha < 240)
			{
				return false;
			}
		}
		StringBuilder cls = new StringBuilder(256);
		GetClassName(hWnd, cls, 256);
		string className = cls.ToString();
		switch (className)
		{
		case "Progman":
		case "WorkerW":
		case "Shell_TrayWnd":
		case "Shell_SecondaryTrayWnd":
			return false;
		}
		style = GetWindowLong(hWnd, -16);
		return true;
	}

	private static bool CoversRect(RECT outer, RECT inner, int tolerance)
	{
		return outer.Left <= inner.Left + tolerance
			&& outer.Top <= inner.Top + tolerance
			&& outer.Right >= inner.Right - tolerance
			&& outer.Bottom >= inner.Bottom - tolerance;
	}

	/// <summary>
	/// Computes the minimum occlusion level across ALL visible, non-cloaked main windows of targetProcessName.
	/// Returns None if any visible target window remains uncovered; Maximized if every visible target window
	/// is completely covered by an opaque maximized/work-area window above it in Z-order; Fullscreen if every
	/// visible target window is covered by a true/borderless fullscreen app (or all target windows are cloaked
	/// on another Virtual Desktop).
	/// </summary>
	public static OcclusionLevel GetProcessOcclusionLevel(string targetProcessName)
	{
		try
		{
			IntPtr shellWnd = GetShellWindow();
			IntPtr desktopWnd = GetDesktopWindow();

			HashSet<uint> targetPids = new HashSet<uint>();
			if (!string.IsNullOrEmpty(targetProcessName))
			{
				Process[] procs = Process.GetProcessesByName(targetProcessName);
				try
				{
					foreach (Process p in procs)
					{
						targetPids.Add((uint)p.Id);
					}
				}
				finally
				{
					foreach (Process p in procs)
					{
						p.Dispose();
					}
				}
			}

			List<IntPtr> visibleTargets = new List<IntPtr>();
			bool foundCloakedTarget = false;
			if (targetPids.Count > 0)
			{
				EnumWindows((hWnd, _) =>
				{
					GetWindowThreadProcessId(hWnd, out uint pid);
					if (!targetPids.Contains(pid))
					{
						return true;
					}
					if (!IsWindowVisible(hWnd) || IsIconic(hWnd))
					{
						return true;
					}
					if (!GetAccurateWindowRect(hWnd, out RECT tr) || (tr.Right - tr.Left) < 200 || (tr.Bottom - tr.Top) < 150)
					{
						return true;
					}
					if (IsWindowCloaked(hWnd))
					{
						foundCloakedTarget = true;
						return true;
					}
					visibleTargets.Add(hWnd);
					return true;
				}, IntPtr.Zero);
			}

			if (visibleTargets.Count == 0)
			{
				if (foundCloakedTarget)
				{
					return OcclusionLevel.Fullscreen;
				}
				// Fallback when target process has no matched window (e.g. testing in another host)
				IntPtr fg = GetForegroundWindow();
				if (IsOpaqueOccludingWindow(fg, shellWnd, desktopWnd, targetPids, out int fgStyle)
					&& (fgStyle & 0xC00000) != 0xC00000
					&& GetAccurateWindowRect(fg, out RECT fgRect))
				{
					MONITORINFO fgMonInfo = default(MONITORINFO);
					fgMonInfo.cbSize = Marshal.SizeOf(fgMonInfo);
					if (GetMonitorInfo(MonitorFromWindow(fg, 2u), ref fgMonInfo)
						&& CoversRect(fgRect, fgMonInfo.rcMonitor, 2))
					{
						return OcclusionLevel.Fullscreen;
					}
				}
				return OcclusionLevel.None;
			}

			OcclusionLevel minLevel = OcclusionLevel.Fullscreen;
			foreach (IntPtr targetHwnd in visibleTargets)
			{
				if (!GetAccurateWindowRect(targetHwnd, out RECT targetRect))
				{
					return OcclusionLevel.None;
				}
				IntPtr targetMon = MonitorFromWindow(targetHwnd, 2u);
				MONITORINFO monInfo = default(MONITORINFO);
				monInfo.cbSize = Marshal.SizeOf(monInfo);
				if (!GetMonitorInfo(targetMon, ref monInfo))
				{
					return OcclusionLevel.None;
				}

				OcclusionLevel winLevel = OcclusionLevel.None;
				IntPtr cur = GetWindow(targetHwnd, 3u /* GW_HWNDPREV */);
				int guard = 0;
				while (cur != IntPtr.Zero && guard++ < 128)
				{
					if (IsOpaqueOccludingWindow(cur, shellWnd, desktopWnd, targetPids, out int style)
						&& GetAccurateWindowRect(cur, out RECT wRect))
					{
						if ((style & 0xC00000) != 0xC00000 && CoversRect(wRect, monInfo.rcMonitor, 2))
						{
							winLevel = OcclusionLevel.Fullscreen;
							break;
						}
						if (winLevel < OcclusionLevel.Maximized
							&& (IsZoomed(cur) || CoversRect(wRect, monInfo.rcWork, 4))
							&& CoversRect(wRect, targetRect, 8))
						{
							winLevel = OcclusionLevel.Maximized;
						}
					}
					cur = GetWindow(cur, 3u /* GW_HWNDPREV */);
				}

				if (winLevel < minLevel)
				{
					minLevel = winLevel;
				}
				if (minLevel == OcclusionLevel.None)
				{
					return OcclusionLevel.None;
				}
			}

			return minLevel;
		}
		catch
		{
			return OcclusionLevel.None;
		}
	}

	public static bool IsFullscreenCoveringProcess(string targetProcessName)
	{
		return GetProcessOcclusionLevel(targetProcessName) == OcclusionLevel.Fullscreen;
	}

	public static bool IsFullscreenAppInForeground()
	{
		try
		{
			IntPtr foregroundWindow = GetForegroundWindow();
			if (foregroundWindow == IntPtr.Zero || foregroundWindow == GetShellWindow() || foregroundWindow == GetDesktopWindow())
			{
				return false;
			}
			StringBuilder stringBuilder = new StringBuilder(256);
			GetClassName(foregroundWindow, stringBuilder, 256);
			string text = stringBuilder.ToString();
			switch (text)
			{
			case "Progman":
			case "WorkerW":
			case "Shell_TrayWnd":
			case "Shell_SecondaryTrayWnd":
				return false;
			default:
			{
				int windowLong = GetWindowLong(foregroundWindow, -16);
				if ((windowLong & 0xC00000) == 12582912)
				{
					return false;
				}
				int windowLong2 = GetWindowLong(foregroundWindow, -20);
				if (((uint)windowLong2 & 0x80u) != 0)
				{
					return false;
				}
				if (!GetWindowRect(foregroundWindow, out var rect))
				{
					return false;
				}
				MONITORINFO info = default(MONITORINFO);
				info.cbSize = Marshal.SizeOf(info);
				if (!GetMonitorInfo(MonitorFromWindow(foregroundWindow, 2u), ref info))
				{
					return false;
				}
				bool flag = rect.Left <= info.rcMonitor.Left && rect.Top <= info.rcMonitor.Top && rect.Right >= info.rcMonitor.Right && rect.Bottom >= info.rcMonitor.Bottom;
				if (flag)
				{
					StringBuilder stringBuilder2 = new StringBuilder(128);
					GetWindowText(foregroundWindow, stringBuilder2, 128);
					LastFullscreenInfo = "[" + text + "] " + stringBuilder2;
				}
				return flag;
			}
			}
		}
		catch
		{
			return false;
		}
	}

	public static TimeSpan IdleTime()
	{
		try
		{
			LASTINPUTINFO plii = default(LASTINPUTINFO);
			plii.cbSize = (uint)Marshal.SizeOf(plii);
			if (!GetLastInputInfo(ref plii))
			{
				return TimeSpan.Zero;
			}
			uint num = (uint)Environment.TickCount - plii.dwTime;
			return TimeSpan.FromMilliseconds(num);
		}
		catch
		{
			return TimeSpan.Zero;
		}
	}
}
