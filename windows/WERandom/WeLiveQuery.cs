using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace WERandom;

/// <summary>
/// Queries Wallpaper Engine's live playing wallpaper on a given monitor via its official CLI
/// (<c>wallpaper64.exe -control getWallpaper</c>). Uses a strictly headless Windows Pseudo Console
/// (ConPTY, without <c>CREATE_NO_WINDOW</c> so Windows never spawns a secondary visible
/// <c>conhost.exe</c>) to capture <c>CONOUT$</c> from GUI-subsystem <c>wallpaper64.exe</c>.
/// </summary>
internal static class WeLiveQuery
{
	private static readonly Regex AnsiOscRe = new Regex(@"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)", RegexOptions.Compiled);
	private static readonly Regex AnsiCsiRe = new Regex(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
	private static readonly Regex AnsiSingleRe = new Regex(@"\x1B[@-Z\\-_]", RegexOptions.Compiled);
	private static readonly Regex DrivePathRe = new Regex(@"[A-Za-z]:[/\\][^\r\n""<>|*?]+", RegexOptions.Compiled);

	// 0 = unknown, 1 = direct RedirectStandardOutput works, 2 = headless ConPTY works
	private static volatile int _captureMode;
	private static volatile bool _directTriedAndEmpty;
	private static volatile bool _preferMonitorArg;
	private static int _loggedSuccess;
	private static int _loggedUnparsed;

	public static Action<string> Log;

	public static bool IsWallpaperEngineRunning()
	{
		try
		{
			Process[] p64 = Process.GetProcessesByName("wallpaper64");
			bool running = p64.Length > 0;
			foreach (Process p in p64) { p.Dispose(); }
			if (running)
			{
				return true;
			}
			Process[] p32 = Process.GetProcessesByName("wallpaper32");
			running = p32.Length > 0;
			foreach (Process p in p32) { p.Dispose(); }
			return running;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// Returns the live wallpaper file path (e.g. project.json or video.mp4) currently playing
	/// on the target monitor, or null if WE is not running or query fails.
	/// Never launches Wallpaper Engine if it is not already running.
	/// </summary>
	public static string QueryWallpaperPath(string weExe, string monitorKey, int monitorIndex = -1)
	{
		if (string.IsNullOrWhiteSpace(weExe) || !File.Exists(weExe) || !IsWallpaperEngineRunning())
		{
			return null;
		}

		string safeKey = SanitizeLocation(monitorKey);
		var candidates = new List<KeyValuePair<bool, string>>();
		if (_preferMonitorArg && monitorIndex >= 0)
		{
			candidates.Add(new KeyValuePair<bool, string>(true, "-control getWallpaper -monitor " + monitorIndex));
			if (!string.IsNullOrEmpty(safeKey))
			{
				candidates.Add(new KeyValuePair<bool, string>(false, "-control getWallpaper -location \"" + safeKey + "\""));
			}
		}
		else
		{
			if (!string.IsNullOrEmpty(safeKey))
			{
				candidates.Add(new KeyValuePair<bool, string>(false, "-control getWallpaper -location \"" + safeKey + "\""));
			}
			if (monitorIndex >= 0)
			{
				candidates.Add(new KeyValuePair<bool, string>(true, "-control getWallpaper -monitor " + monitorIndex));
			}
		}
		if (candidates.Count == 0)
		{
			candidates.Add(new KeyValuePair<bool, string>(false, "-control getWallpaper"));
		}

		foreach (var cand in candidates)
		{
			string path = QueryOnce(weExe, cand.Value);
			if (!string.IsNullOrEmpty(path))
			{
				_preferMonitorArg = cand.Key;
				return NormalizeWallpaperFilePath(path);
			}
		}
		return null;
	}

	private static string QueryOnce(string weExe, string args)
	{
		int mode = _captureMode;
		if (mode == 1)
		{
			return TryQueryDirect(weExe, args);
		}
		if (mode == 2)
		{
			return TryQueryViaConPty(weExe, args);
		}

		if (!_directTriedAndEmpty)
		{
			string direct = TryQueryDirect(weExe, args);
			if (!string.IsNullOrEmpty(direct))
			{
				_captureMode = 1;
				LogOnce(ref _loggedSuccess, "WE 实时壁纸查询已就绪（直接管道模式）");
				return direct;
			}
			_directTriedAndEmpty = true;
		}

		string conpty = TryQueryViaConPty(weExe, args);
		if (!string.IsNullOrEmpty(conpty))
		{
			_captureMode = 2;
			LogOnce(ref _loggedSuccess, "WE 实时壁纸查询已就绪（无头 ConPTY 模式）");
			return conpty;
		}
		return null;
	}

	private static void LogOnce(ref int flag, string msg)
	{
		if (Interlocked.Exchange(ref flag, 1) == 0)
		{
			try { Log?.Invoke(msg); } catch { }
		}
	}

	private static string TryQueryDirect(string weExe, string args)
	{
		try
		{
			var psi = new ProcessStartInfo
			{
				FileName = weExe,
				Arguments = args,
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				WorkingDirectory = Path.GetDirectoryName(weExe) ?? ""
			};
			using Process p = Process.Start(psi);
			if (p == null)
			{
				return null;
			}
			using var ms = new MemoryStream(512);
			var readDone = new ManualResetEventSlim(false);
			ThreadPool.QueueUserWorkItem(delegate
			{
				try
				{
					p.StandardOutput.BaseStream.CopyTo(ms);
				}
				catch
				{
				}
				finally
				{
					readDone.Set();
				}
			});
			if (!p.WaitForExit(2000))
			{
				try { p.Kill(); } catch { }
				return null;
			}
			readDone.Wait(500);
			return ExtractWallpaperPath(ms.ToArray(), logOnFail: false);
		}
		catch
		{
			return null;
		}
	}

	private static string TryQueryViaConPty(string weExe, string args)
	{
		if (weExe.IndexOf('"') >= 0 || weExe.IndexOf('\r') >= 0 || weExe.IndexOf('\n') >= 0)
		{
			return null;
		}
		SafeFileHandle inRead = null, inWrite = null, outRead = null, outWrite = null;
		IntPtr hPC = IntPtr.Zero;
		IntPtr attrList = IntPtr.Zero;
		bool attrListInitialized = false;
		PROCESS_INFORMATION pi = default;
		try
		{
			if (!CreatePipe(out inRead, out inWrite, IntPtr.Zero, 0) ||
				!CreatePipe(out outRead, out outWrite, IntPtr.Zero, 0))
			{
				return null;
			}

			// Wide headless pseudo-console (1024 cols) so long wallpaper paths never wrap across lines
			var size = new COORD { X = 1024, Y = 16 };
			int hr = CreatePseudoConsole(size, inRead.DangerousGetHandle(), outWrite.DangerousGetHandle(), 0, out hPC);
			if (hr != 0 || hPC == IntPtr.Zero)
			{
				return null;
			}

			// Close the ends owned by ConPTY so EOF fires cleanly when ConPTY closes
			inRead.Dispose(); inRead = null;
			outWrite.Dispose(); outWrite = null;

			IntPtr lpSize = IntPtr.Zero;
			InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);
			if (lpSize == IntPtr.Zero)
			{
				return null;
			}
			attrList = Marshal.AllocHGlobal(lpSize);
			if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref lpSize))
			{
				return null;
			}
			attrListInitialized = true;

			if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, hPC, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
			{
				return null;
			}

			var si = new STARTUPINFOEX();
			si.StartupInfo.cb = Marshal.SizeOf(typeof(STARTUPINFOEX));
			si.StartupInfo.dwFlags = STARTF_USESHOWWINDOW | STARTF_FORCEOFFFEEDBACK;
			si.StartupInfo.wShowWindow = SW_HIDE;
			si.lpAttributeList = attrList;

			string cmdLine = "cmd.exe /d /c chcp 65001 >nul & start \"\" /b /wait \"" + weExe + "\" " + args;
			var cmdBuf = new StringBuilder(cmdLine);

			// IMPORTANT: Do NOT pass CREATE_NO_WINDOW alongside PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE!
			// Combining CREATE_NO_WINDOW with ConPTY causes Windows to detach cmd.exe from the headless
			// ConPTY, spawning a second non-headless conhost.exe (window flash) and yielding 0 bytes.
			if (!CreateProcessW(
				null,
				cmdBuf,
				IntPtr.Zero,
				IntPtr.Zero,
				false,
				EXTENDED_STARTUPINFO_PRESENT,
				IntPtr.Zero,
				Path.GetDirectoryName(weExe),
				ref si,
				out pi))
			{
				return null;
			}

			var rawOut = new MemoryStream(1024);
			var readDone = new ManualResetEventSlim(false);
			SafeFileHandle readerHandle = outRead;
			ThreadPool.QueueUserWorkItem(delegate
			{
				try
				{
					using var fs = new FileStream(readerHandle, FileAccess.Read, 4096, isAsync: false);
					byte[] buf = new byte[4096];
					int n;
					while ((n = fs.Read(buf, 0, buf.Length)) > 0)
					{
						rawOut.Write(buf, 0, n);
						if (rawOut.Length > 65536)
						{
							break;
						}
					}
				}
				catch
				{
				}
				finally
				{
					readDone.Set();
				}
			});
			// Ownership of outRead moved into FileStream above
			outRead = null;

			uint wait = WaitForSingleObject(pi.hProcess, 3000);
			if (wait != WAIT_OBJECT_0)
			{
				try { TerminateProcess(pi.hProcess, 1); } catch { }
			}

			// Give ConPTY a brief moment to flush trailing bytes, then close it to signal EOF
			Thread.Sleep(50);
			ClosePseudoConsole(hPC);
			hPC = IntPtr.Zero;
			readDone.Wait(800);

			return ExtractWallpaperPath(rawOut.ToArray(), logOnFail: true);
		}
		catch
		{
			return null;
		}
		finally
		{
			if (pi.hThread != IntPtr.Zero) { CloseHandle(pi.hThread); }
			if (pi.hProcess != IntPtr.Zero) { CloseHandle(pi.hProcess); }
			if (hPC != IntPtr.Zero) { try { ClosePseudoConsole(hPC); } catch { } }
			if (attrListInitialized) { try { DeleteProcThreadAttributeList(attrList); } catch { } }
			if (attrList != IntPtr.Zero) { Marshal.FreeHGlobal(attrList); }
			inRead?.Dispose();
			inWrite?.Dispose();
			outRead?.Dispose();
			outWrite?.Dispose();
		}
	}

	private static string ExtractWallpaperPath(byte[] bytes, bool logOnFail)
	{
		if (bytes == null || bytes.Length == 0)
		{
			return null;
		}
		string utf8 = Encoding.UTF8.GetString(bytes);
		string p = TryExtractFromText(utf8);
		if (!string.IsNullOrEmpty(p))
		{
			return p;
		}
		try
		{
			string ansi = Encoding.Default.GetString(bytes);
			p = TryExtractFromText(ansi);
			if (!string.IsNullOrEmpty(p))
			{
				return p;
			}
		}
		catch
		{
		}
		if (logOnFail)
		{
			string clean = StripAnsi(utf8).Trim();
			if (clean.Length > 0)
			{
				if (clean.Length > 160)
				{
					clean = clean.Substring(0, 160) + "...";
				}
				LogOnce(ref _loggedUnparsed, "WE getWallpaper 返回未识别输出：" + clean.Replace("\r", " ").Replace("\n", " "));
			}
		}
		return null;
	}

	private static string StripAnsi(string text)
	{
		string clean = AnsiOscRe.Replace(text, "");
		clean = AnsiCsiRe.Replace(clean, "");
		clean = AnsiSingleRe.Replace(clean, "");
		return clean.Replace('\0', '\n');
	}

	private static string TryExtractFromText(string text)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			return null;
		}
		string clean = StripAnsi(text);
		string[] lines = clean.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
		for (int i = lines.Length - 1; i >= 0; i--)
		{
			string line = lines[i].Trim().Trim('"').Trim();
			if (line.Length < 4)
			{
				continue;
			}
			string hit = TryValidateCandidatePath(line);
			if (!string.IsNullOrEmpty(hit))
			{
				return hit;
			}
			// Fallback: extract embedded drive path if line has leading console text
			MatchCollection mc = DrivePathRe.Matches(line);
			for (int j = mc.Count - 1; j >= 0; j--)
			{
				hit = TryValidateCandidatePath(mc[j].Value.Trim().Trim('"').Trim());
				if (!string.IsNullOrEmpty(hit))
				{
					return hit;
				}
			}
		}
		return null;
	}

	private static string TryValidateCandidatePath(string candidate)
	{
		if (string.IsNullOrWhiteSpace(candidate) || candidate.Length < 4)
		{
			return null;
		}
		bool looksWinPath = (candidate.Length >= 3 && char.IsLetter(candidate[0]) && candidate[1] == ':' && (candidate[2] == '\\' || candidate[2] == '/'))
			|| candidate.StartsWith("\\\\", StringComparison.Ordinal);
		if (!looksWinPath)
		{
			return null;
		}
		try
		{
			string norm = Path.GetFullPath(candidate.Replace('/', Path.DirectorySeparatorChar));
			if (File.Exists(norm) || Directory.Exists(norm))
			{
				return norm;
			}
		}
		catch
		{
		}
		return null;
	}

	private static string NormalizeWallpaperFilePath(string path)
	{
		try
		{
			string full = Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar));
			if (Directory.Exists(full))
			{
				string pj = Path.Combine(full, "project.json");
				if (File.Exists(pj))
				{
					return pj;
				}
			}
			return full;
		}
		catch
		{
			return path;
		}
	}

	private static string SanitizeLocation(string key)
	{
		if (string.IsNullOrWhiteSpace(key))
		{
			return "";
		}
		string s = key.Trim();
		if (s.IndexOf('"') >= 0 || s.IndexOf('\r') >= 0 || s.IndexOf('\n') >= 0 || s.IndexOf('%') >= 0)
		{
			return "";
		}
		return s;
	}

	// ---- Win32 ConPTY interop ----

	private const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
	private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
	private const int STARTF_USESHOWWINDOW = 0x00000001;
	private const int STARTF_FORCEOFFFEEDBACK = 0x00000080;
	private const short SW_HIDE = 0;
	private const uint WAIT_OBJECT_0 = 0x00000000;

	[StructLayout(LayoutKind.Sequential)]
	private struct COORD
	{
		public short X;
		public short Y;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct STARTUPINFO
	{
		public int cb;
		public string lpReserved;
		public string lpDesktop;
		public string lpTitle;
		public int dwX;
		public int dwY;
		public int dwXSize;
		public int dwYSize;
		public int dwXCountChars;
		public int dwYCountChars;
		public int dwFillAttribute;
		public int dwFlags;
		public short wShowWindow;
		public short cbReserved2;
		public IntPtr lpReserved2;
		public IntPtr hStdInput;
		public IntPtr hStdOutput;
		public IntPtr hStdError;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct STARTUPINFOEX
	{
		public STARTUPINFO StartupInfo;
		public IntPtr lpAttributeList;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct PROCESS_INFORMATION
	{
		public IntPtr hProcess;
		public IntPtr hThread;
		public int dwProcessId;
		public int dwThreadId;
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, int nSize);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern int CreatePseudoConsole(COORD size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern void ClosePseudoConsole(IntPtr hPC);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr Attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

	[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool CreateProcessW(
		string lpApplicationName,
		StringBuilder lpCommandLine,
		IntPtr lpProcessAttributes,
		IntPtr lpThreadAttributes,
		bool bInheritHandles,
		uint dwCreationFlags,
		IntPtr lpEnvironment,
		string lpCurrentDirectory,
		ref STARTUPINFOEX lpStartupInfo,
		out PROCESS_INFORMATION lpProcessInformation);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool CloseHandle(IntPtr hObject);
}
