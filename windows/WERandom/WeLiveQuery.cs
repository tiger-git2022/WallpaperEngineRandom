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
		return HasActiveProcess("wallpaper64") || HasActiveProcess("wallpaper32");
	}

	private static bool HasActiveProcess(string name)
	{
		Process[] procs = null;
		try
		{
			procs = Process.GetProcessesByName(name);
			foreach (Process p in procs)
			{
				if (IsProcessActive(p))
				{
					return true;
				}
			}
			return false;
		}
		catch
		{
			return false;
		}
		finally
		{
			if (procs != null)
			{
				foreach (Process p in procs)
				{
					try { p.Dispose(); } catch { }
				}
			}
		}
	}

	private static bool IsProcessActive(Process p)
	{
		try
		{
			if (p.HasExited)
			{
				return false;
			}
			ProcessThreadCollection threads = p.Threads;
			if (threads.Count == 0)
			{
				return false;
			}
			foreach (ProcessThread t in threads)
			{
				if (t.ThreadState != System.Diagnostics.ThreadState.Wait || t.WaitReason != ThreadWaitReason.Suspended)
				{
					return true;
				}
			}
			// Every thread is Suspended — treat as a stuck/zombie helper rather than an active WE instance.
			return false;
		}
		catch
		{
			// Access denied (e.g. elevated WE) or transient error: conservatively treat as running.
			return true;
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
				try { p.WaitForExit(500); } catch { }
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
		IntPtr hJob = IntPtr.Zero;
		IntPtr attrList = IntPtr.Zero;
		bool attrListInitialized = false;
		bool assignedToJob = false;
		bool treeTerminated = false;
		long launchFileTime = DateTime.UtcNow.ToFileTimeUtc();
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

			// Bind the entire cmd.exe -> wallpaper64.exe process tree to a kill-on-close Job Object
			// so timeouts, abnormal exits, or host crashes can never leave orphaned wallpaper64.exe children behind.
			hJob = CreateKillOnCloseJob();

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
			uint createFlags = EXTENDED_STARTUPINFO_PRESENT | (hJob != IntPtr.Zero ? CREATE_SUSPENDED : 0u);
			launchFileTime = DateTime.UtcNow.ToFileTimeUtc();
			if (!CreateProcessW(
				null,
				cmdBuf,
				IntPtr.Zero,
				IntPtr.Zero,
				false,
				createFlags,
				IntPtr.Zero,
				Path.GetDirectoryName(weExe),
				ref si,
				out pi))
			{
				return null;
			}

			if (hJob != IntPtr.Zero)
			{
				assignedToJob = AssignProcessToJobObject(hJob, pi.hProcess);
				if (ResumeThread(pi.hThread) == unchecked((uint)-1))
				{
					TerminateProcessTree(hJob, assignedToJob, pi.hProcess, pi.dwProcessId, launchFileTime);
					treeTerminated = true;
					return null;
				}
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
			bool timedOut = wait != WAIT_OBJECT_0;
			if (timedOut)
			{
				TerminateProcessTree(hJob, assignedToJob, pi.hProcess, pi.dwProcessId, launchFileTime);
				treeTerminated = true;
			}
			else
			{
				// Give ConPTY a brief moment to flush trailing bytes, then close it to signal EOF
				Thread.Sleep(50);
			}

			ClosePseudoConsole(hPC);
			hPC = IntPtr.Zero;
			readDone.Wait(timedOut ? 200 : 800);

			if (!treeTerminated)
			{
				// Clean up any straggling grandchild (e.g. wallpaper64.exe) even if cmd.exe exited early
				TerminateProcessTree(hJob, assignedToJob, pi.hProcess, pi.dwProcessId, launchFileTime);
				treeTerminated = true;
			}

			if (timedOut)
			{
				return null;
			}

			return ExtractWallpaperPath(rawOut.ToArray(), logOnFail: true);
		}
		catch
		{
			return null;
		}
		finally
		{
			if (!treeTerminated && (pi.hProcess != IntPtr.Zero || (assignedToJob && hJob != IntPtr.Zero)))
			{
				TerminateProcessTree(hJob, assignedToJob, pi.hProcess, pi.dwProcessId, launchFileTime);
			}
			if (hJob != IntPtr.Zero) { CloseHandle(hJob); }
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

	private static IntPtr CreateKillOnCloseJob()
	{
		IntPtr hJob = CreateJobObjectW(IntPtr.Zero, null);
		if (hJob == IntPtr.Zero)
		{
			return IntPtr.Zero;
		}
		var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
		info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
		if (!SetInformationJobObject(hJob, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION))))
		{
			CloseHandle(hJob);
			return IntPtr.Zero;
		}
		return hJob;
	}

	private static void TerminateProcessTree(IntPtr hJob, bool assignedToJob, IntPtr hProcess, int rootPid, long launchFileTime)
	{
		if (assignedToJob && hJob != IntPtr.Zero)
		{
			try { TerminateJobObject(hJob, 1); } catch { }
		}
		else
		{
			if (rootPid > 0)
			{
				KillDescendantsFallback(rootPid, launchFileTime);
			}
			if (hProcess != IntPtr.Zero)
			{
				try { TerminateProcess(hProcess, 1); } catch { }
			}
		}
		if (hProcess != IntPtr.Zero)
		{
			try { WaitForSingleObject(hProcess, 500); } catch { }
		}
	}

	private static void KillDescendantsFallback(int rootPid, long launchFileTime)
	{
		IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
		if (snap == IntPtr.Zero || snap == INVALID_HANDLE_VALUE)
		{
			return;
		}
		try
		{
			var childrenByParent = new Dictionary<uint, List<uint>>();
			var pe = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W)) };
			if (Process32FirstW(snap, ref pe))
			{
				do
				{
					if (!childrenByParent.TryGetValue(pe.th32ParentProcessID, out List<uint> list))
					{
						list = new List<uint>();
						childrenByParent[pe.th32ParentProcessID] = list;
					}
					list.Add(pe.th32ProcessID);
				} while (Process32NextW(snap, ref pe));
			}

			var queue = new Queue<uint>();
			var visited = new HashSet<uint> { (uint)rootPid };
			queue.Enqueue((uint)rootPid);
			var descendants = new List<uint>();
			while (queue.Count > 0)
			{
				uint cur = queue.Dequeue();
				if (childrenByParent.TryGetValue(cur, out List<uint> kids))
				{
					foreach (uint kid in kids)
					{
						if (visited.Add(kid))
						{
							descendants.Add(kid);
							queue.Enqueue(kid);
						}
					}
				}
			}

			// Kill deepest descendants first; verify creation time to guard against PID reuse.
			long minCreationFt = launchFileTime - 20_000_000L; // 2 seconds tolerance
			for (int i = descendants.Count - 1; i >= 0; i--)
			{
				IntPtr hChild = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION, false, descendants[i]);
				if (hChild == IntPtr.Zero)
				{
					continue;
				}
				try
				{
					if (GetProcessTimes(hChild, out long createFt, out _, out _, out _) && createFt >= minCreationFt)
					{
						TerminateProcess(hChild, 1);
					}
				}
				catch
				{
				}
				finally
				{
					CloseHandle(hChild);
				}
			}
		}
		catch
		{
		}
		finally
		{
			CloseHandle(snap);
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

	// ---- Win32 ConPTY & Job Object interop ----

	private const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
	private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
	private const uint CREATE_SUSPENDED = 0x00000004;
	private const int STARTF_USESHOWWINDOW = 0x00000001;
	private const int STARTF_FORCEOFFFEEDBACK = 0x00000080;
	private const short SW_HIDE = 0;
	private const uint WAIT_OBJECT_0 = 0x00000000;
	private const int JobObjectExtendedLimitInformation = 9;
	private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
	private const uint TH32CS_SNAPPROCESS = 0x00000002;
	private const uint PROCESS_TERMINATE = 0x0001;
	private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
	private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

	[StructLayout(LayoutKind.Sequential)]
	private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
	{
		public long PerProcessUserTimeLimit;
		public long PerJobUserTimeLimit;
		public uint LimitFlags;
		public UIntPtr MinimumWorkingSetSize;
		public UIntPtr MaximumWorkingSetSize;
		public uint ActiveProcessLimit;
		public UIntPtr Affinity;
		public uint PriorityClass;
		public uint SchedulingClass;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct IO_COUNTERS
	{
		public ulong ReadOperationCount;
		public ulong WriteOperationCount;
		public ulong OtherOperationCount;
		public ulong ReadTransferCount;
		public ulong WriteTransferCount;
		public ulong OtherTransferCount;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
	{
		public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
		public IO_COUNTERS IoInfo;
		public UIntPtr ProcessMemoryLimit;
		public UIntPtr JobMemoryLimit;
		public UIntPtr PeakProcessMemoryUsed;
		public UIntPtr PeakJobMemoryUsed;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct PROCESSENTRY32W
	{
		public uint dwSize;
		public uint cntUsage;
		public uint th32ProcessID;
		public IntPtr th32DefaultHeapID;
		public uint th32ModuleID;
		public uint cntThreads;
		public uint th32ParentProcessID;
		public int pcPriClassBase;
		public uint dwFlags;
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
		public string szExeFile;
	}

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

	[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string lpName);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool SetInformationJobObject(IntPtr hJob, int JobObjectInfoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern uint ResumeThread(IntPtr hThread);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

	[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

	[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);
}
