using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace WERandom;

/// <summary>
/// Loopback-only HTTP + SSE service (127.0.0.1:&lt;port&gt;) that syncs Wallpaper Engine's active
/// video wallpaper to external web/Electron skins. Skips scene/web wallpapers (keep_last or hide),
/// supports Range/206 video streaming, preview fallback, and live settings updates over SSE.
/// </summary>
public sealed class BgVideoService : IDisposable
{
	private sealed class MediaEntry
	{
		public string VideoPath;
		public string PreviewPath;
	}

	private sealed class ActiveInfo
	{
		public string Id;
		public string Title;
		public string Type = "video";
		public string VideoPath;
		public string PreviewPath;
		public string Url;
		public string PreviewUrl;
		public long UpdatedAt;
		public long MtimeTicks;
		public long FileSize;
	}

	private sealed class DesktopInfo
	{
		public string Id;
		public string Title;
		public string Type;
		public bool Skipped;
		public string Reason;
	}

	private sealed class ActivePlaylistInfo
	{
		public bool Active;
		public string Name = "";
		public List<string> Items = new List<string>();

		public HashSet<string> GetFolderIdSet()
		{
			var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (string raw in Items)
			{
				if (string.IsNullOrWhiteSpace(raw))
				{
					continue;
				}
				try
				{
					string full = Path.GetFullPath(raw.Trim().Replace('/', Path.DirectorySeparatorChar));
					string dir = Path.GetDirectoryName(full);
					string id = Path.GetFileName(dir);
					if (!string.IsNullOrEmpty(id))
					{
						set.Add(id);
					}
				}
				catch
				{
				}
			}
			return set;
		}
	}

	private sealed class SseClient
	{
		public TcpClient Tcp;
		public NetworkStream Stream;
		public readonly object WriteLock = new object();
		public volatile bool Closed;
	}

	private static readonly Regex VideoRouteRe = new Regex("^/media/(\\d+)/video$", RegexOptions.Compiled);
	private static readonly Regex PreviewRouteRe = new Regex("^/preview/(\\d+)$", RegexOptions.Compiled);
	private static readonly Regex RangeHeaderRe = new Regex("^bytes=(\\d*)-(\\d*)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

	[DllImport("winmm.dll")]
	private static extern uint timeBeginPeriod(uint uPeriod);

	[DllImport("winmm.dll")]
	private static extern uint timeEndPeriod(uint uPeriod);

	private static readonly HashSet<string> VideoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".webm" };
	private static readonly string[] PreviewCandidates = { "preview.jpg", "preview.gif", "preview.png", "preview.jpeg", "preview.webp" };
	private const int MaxMediaRevisions = 32;
	private const int HistoryLimit = 10;

	private readonly Engine _engine;
	private readonly object _stateLock = new object();
	private readonly object _clientsLock = new object();
	private readonly object _mediaSocketsLock = new object();
	private readonly object _watchLock = new object();
	private readonly List<SseClient> _clients = new List<SseClient>();
	private readonly HashSet<TcpClient> _mediaSockets = new HashSet<TcpClient>();
	private readonly Dictionary<int, MediaEntry> _media = new Dictionary<int, MediaEntry>();
	private readonly Queue<int> _mediaOrder = new Queue<int>();
	private readonly Dictionary<string, string> _pollSigs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, long> _failedDecodeIds = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
	private readonly Random _rng = new Random();

	private TcpListener _listener;
	private Thread _acceptThread;
	private Timer _pollTimer;
	private Timer _heartbeatTimer;
	private Timer _debounceTimer;
	private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();

	private volatile bool _running;
	private int _listeningPort;
	private long _startedAtMs;
	private int _revision;
	private ActiveInfo _active;
	private DesktopInfo _desktop;
	private string _activePlaylistName = "";
	private string _activeMonitorLabel = "";
	private string _lastUnsupportedDesktopKey = "";
	private string _lastCurrentJson = "";
	private string _lastError = "";
	private string _listenError = "";
	private string _streamWarning = "";
	private string _streamEngine = "";
	private double _actualStreamFps;
	private string _watchedConfigDir = "";
	private int _streamSessionId;
	private int _captureTargetVersion;
	private long _lastLivePollMs;
	private int _livePollBusy;
	private int _livePollMisses;
	private int _refreshingFlag;
	private int _refreshQueuedFlag;
	private int _occlusionLevel;
	private long _lastOcclusionPollMs;

	public event Action StateChanged;
	public event Action SettingsChanged;

	public BgVideoService(Engine engine)
	{
		_engine = engine;
		WeLiveQuery.Log = msg => _engine.Log.Log(msg);
	}

	public bool IsRunning => _running;
	public int ListeningPort => _listeningPort;

	public string StatusSummary
	{
		get
		{
			lock (_stateLock)
			{
				if (!_engine.Cfg.BgVideoEnabled)
				{
					return "已关闭";
				}
				if (!string.IsNullOrEmpty(_listenError))
				{
					return "启动失败：" + _listenError;
				}
				if (!_running)
				{
					return "未运行";
				}
				string addr = "http://127.0.0.1:" + _listeningPort;
				string monTag = string.IsNullOrEmpty(_activeMonitorLabel) ? "" : (" · " + _activeMonitorLabel);
				if (IsDesktopStreamMode())
				{
					string warn = string.IsNullOrEmpty(_streamWarning) ? "" : " · " + _streamWarning;
					string title = _desktop != null && !string.IsNullOrEmpty(_desktop.Title) ? " · " + _desktop.Title : "";
					string eng = string.IsNullOrEmpty(_streamEngine) ? "" : (_streamEngine + " · ");
					string fpsText = _actualStreamFps > 0.5
						? (eng + "实际 " + _actualStreamFps.ToString("0.0", CultureInfo.InvariantCulture) + " / 目标 " + _engine.Cfg.BgVideoStreamFps + " fps")
						: ("目标 " + _engine.Cfg.BgVideoStreamFps + " fps，等待前端连接");
					return "运行中（桌面实时镜像" + monTag + " · " + fpsText + "）· " + addr + title + warn;
				}
				if (_active != null)
				{
					string extra = "";
					if (_desktop != null && _desktop.Skipped)
					{
						extra = !string.IsNullOrEmpty(_activePlaylistName)
							? ("（桌面当前为 " + _desktop.Type + "，已限定在播放列表「" + _activePlaylistName + "」内）")
							: ("（桌面当前为 " + _desktop.Type + "，已跳过）");
					}
					return "运行中 · " + addr + monTag + " · 当前视频：" + _active.Title + extra;
				}
				if (_desktop != null && _desktop.Skipped)
				{
					string detail = !string.IsNullOrEmpty(_activePlaylistName)
						? ("（播放列表「" + _activePlaylistName + "」中暂无可播视频）")
						: "（暂无可播视频）";
					return "运行中 · " + addr + monTag + " · 桌面当前为 " + _desktop.Type + detail;
				}
				return "运行中 · " + addr + monTag;
			}
		}
	}

	public void Start()
	{
		if (!_engine.Cfg.BgVideoEnabled)
		{
			Stop();
			return;
		}
		int port = ClampPort(_engine.Cfg.BgVideoPort);
		if (_running && _listeningPort == port)
		{
			RefreshAsync();
			return;
		}
		Stop();
		try
		{
			var listener = new TcpListener(IPAddress.Loopback, port);
			listener.Start();
			_listener = listener;
			_listeningPort = port;
			_startedAtMs = UtcNowMs();
			_running = true;
			lock (_stateLock)
			{
				_listenError = "";
			}
			_acceptThread = new Thread(AcceptLoop)
			{
				IsBackground = true,
				Name = "bg-video-http",
				Priority = ThreadPriority.BelowNormal
			};
			_acceptThread.Start();
			ConfigureWatchers();
			_pollTimer = new Timer(_ => PollFiles(), null, 500, 500);
			_heartbeatTimer = new Timer(_ => SendHeartbeats(), null, 25000, 25000);
			RefreshNow();
			PollLiveWallpaperAsync(force: true);
			_engine.Log.Log("背景视频同步服务已启动：http://127.0.0.1:" + port);
		}
		catch (Exception ex)
		{
			lock (_stateLock)
			{
				_listenError = ex.Message;
			}
			_running = false;
			_engine.Log.Log("背景视频同步服务启动失败（端口 " + port + "）：" + ex.Message);
		}
		RaiseStateChanged();
	}

	public void Stop()
	{
		bool wasRunning = _running;
		_running = false;
		try { _pollTimer?.Dispose(); } catch { }
		_pollTimer = null;
		try { _heartbeatTimer?.Dispose(); } catch { }
		_heartbeatTimer = null;
		try { _debounceTimer?.Dispose(); } catch { }
		_debounceTimer = null;
		DisposeWatchers();
		try { _listener?.Stop(); } catch { }
		_listener = null;
		CloseAllSseClients();
		CloseAllMediaSockets();
		if (wasRunning)
		{
			_engine.Log.Log("背景视频同步服务已停止");
		}
		RaiseStateChanged();
	}

	public void Dispose()
	{
		Stop();
	}

	/// <summary>Called after user changes WERandom settings from the UI.</summary>
	public void ApplyConfig()
	{
		if (!_engine.Cfg.BgVideoEnabled)
		{
			Stop();
			return;
		}
		int port = ClampPort(_engine.Cfg.BgVideoPort);
		if (!_running || _listeningPort != port)
		{
			Start();
			return;
		}
		ConfigureWatchers();
		Interlocked.Increment(ref _captureTargetVersion);
		Interlocked.Exchange(ref _lastLivePollMs, 0);
		lock (_stateLock)
		{
			_lastUnsupportedDesktopKey = "";
			_streamWarning = "";
			if (IsDesktopStreamMode() && (_active == null || _active.Type != "stream"))
			{
				_streamSessionId++;
			}
		}
		if (!IsDesktopStreamMode())
		{
			CloseAllMediaSockets();
		}
		BroadcastSettings();
		RefreshAsync();
		PollLiveWallpaperAsync(force: true);
		RaiseStateChanged();
	}

	private bool IsDesktopStreamMode()
	{
		return string.Equals(_engine.Cfg.BgVideoSyncMode, "desktop_stream", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>Picks a random valid video wallpaper (strictly inside WE's active playlist when one is active) and broadcasts it over SSE.</summary>
	public bool SwitchToRandomVideo(string excludeId = null, bool markDecodeError = false)
	{
		if (!_running)
		{
			return false;
		}
		try
		{
			JObj cache = ReadOptionalJsonObj(_engine.CachePath, 2) ?? new JObj();
			List<string> projectDirs;
			List<string> roots = AllowedRoots(out projectDirs);
			ActivePlaylistInfo playlist = ReadCurrentPlaylist();
			var avoid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var hardAvoid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			long now = UtcNowMs();
			lock (_stateLock)
			{
				if (markDecodeError && !string.IsNullOrWhiteSpace(excludeId))
				{
					_failedDecodeIds[excludeId.Trim()] = now;
				}
				PruneFailedDecodeLocked(now);
				foreach (string fid in _failedDecodeIds.Keys)
				{
					avoid.Add(fid);
					hardAvoid.Add(fid);
				}
				if (_active != null && !string.IsNullOrEmpty(_active.Id))
				{
					avoid.Add(_active.Id);
				}
			}
			if (!string.IsNullOrWhiteSpace(excludeId))
			{
				avoid.Add(excludeId.Trim());
				if (markDecodeError)
				{
					hardAvoid.Add(excludeId.Trim());
				}
			}
			string rid, rtitle, rvideo, rpreview;
			bool picked = playlist.Active
				? TryPickRandomVideoFromPlaylist(playlist, cache, roots, avoid, hardAvoid, out rid, out rtitle, out rvideo, out rpreview)
				: TryPickRandomVideo(cache, projectDirs, roots, avoid, out rid, out rtitle, out rvideo, out rpreview);
			if (!picked)
			{
				return false;
			}
			string broadcastPayload = null;
			lock (_stateLock)
			{
				_activePlaylistName = playlist.Active ? (playlist.Name.Length > 0 ? playlist.Name : "当前播放列表") : "";
				ActivateLocked(rid, rtitle, rvideo, rpreview);
				if (_desktop != null && _desktop.Skipped)
				{
					_lastUnsupportedDesktopKey = (_desktop.Id ?? "") + "|" + (_desktop.Type ?? "") + "|" + (playlist.Active ? ("pl:" + playlist.Name + ":" + playlist.Items.Count) : "");
				}
				string nextJson = Json.Write(BuildCurrentJObjLocked(), pretty: false);
				if (nextJson != _lastCurrentJson)
				{
					_lastCurrentJson = nextJson;
					broadcastPayload = nextJson;
				}
			}
			if (broadcastPayload != null)
			{
				BroadcastSse("wallpaper", broadcastPayload);
				RaiseStateChanged();
			}
			return true;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>Broadcasts appearance settings immediately over SSE without restarting the server.</summary>
	public void BroadcastSettings()
	{
		if (!_running)
		{
			return;
		}
		string json = Json.Write(BuildSettingsJObj(), pretty: false);
		BroadcastSse("settings", json);
	}

	/// <summary>Called right after WERandom switches a wallpaper so SSE updates without waiting.</summary>
	public void NotifySwitched()
	{
		if (!_running)
		{
			return;
		}
		ScheduleRefresh(120);
		ThreadPool.QueueUserWorkItem(_ =>
		{
			Thread.Sleep(450);
			if (_running)
			{
				ScheduleRefresh(50);
				PollLiveWallpaperAsync(force: true);
			}
		});
	}

	private void RefreshAsync()
	{
		if (!_running)
		{
			return;
		}
		ThreadPool.QueueUserWorkItem(_ => RefreshNow());
	}

	private void ScheduleRefresh(int delayMs = 200)
	{
		if (!_running)
		{
			return;
		}
		lock (_watchLock)
		{
			if (_debounceTimer == null)
			{
				_debounceTimer = new Timer(_ => RefreshNow(), null, delayMs, Timeout.Infinite);
			}
			else
			{
				_debounceTimer.Change(delayMs, Timeout.Infinite);
			}
		}
	}

	private void DisposeWatchers()
	{
		lock (_watchLock)
		{
			foreach (FileSystemWatcher w in _watchers)
			{
				try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
			}
			_watchers.Clear();
			_watchedConfigDir = "";
		}
	}

	private void ConfigureWatchers()
	{
		string weCfg = ResolveWeConfigPath();
		string weDir = string.IsNullOrEmpty(weCfg) ? "" : (Path.GetDirectoryName(weCfg) ?? "");
		lock (_watchLock)
		{
			if (_watchers.Count > 0 && string.Equals(_watchedConfigDir, weDir, StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
			foreach (FileSystemWatcher w in _watchers)
			{
				try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
			}
			_watchers.Clear();
			_watchedConfigDir = weDir;
			TryWatchFile(weCfg);
			TryWatchFile(_engine.HistoryPath);
			TryWatchFile(_engine.CachePath);
		}
	}

	private void TryWatchFile(string filePath)
	{
		if (string.IsNullOrEmpty(filePath))
		{
			return;
		}
		string dir = Path.GetDirectoryName(filePath);
		string name = Path.GetFileName(filePath);
		if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name) || !Directory.Exists(dir))
		{
			return;
		}
		try
		{
			var fsw = new FileSystemWatcher(dir, name)
			{
				NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime
			};
			fsw.Changed += (_, __) => ScheduleRefresh(200);
			fsw.Created += (_, __) => ScheduleRefresh(200);
			fsw.Renamed += (_, __) => ScheduleRefresh(200);
			fsw.EnableRaisingEvents = true;
			_watchers.Add(fsw);
		}
		catch
		{
		}
		_pollSigs[filePath] = FileSignature(filePath);
	}

	private void PollFiles()
	{
		if (!_running)
		{
			return;
		}
		string weCfg = ResolveWeConfigPath();
		string[] files = { weCfg, _engine.HistoryPath, _engine.CachePath };
		bool changed = false;
		lock (_watchLock)
		{
			foreach (string f in files)
			{
				if (string.IsNullOrEmpty(f))
				{
					continue;
				}
				string sig = FileSignature(f);
				if (!_pollSigs.TryGetValue(f, out string prev) || prev != sig)
				{
					_pollSigs[f] = sig;
					changed = true;
				}
			}
		}
		if (changed)
		{
			ScheduleRefresh(200);
			PollLiveWallpaperAsync(force: true);
		}
		else
		{
			PollLiveWallpaperAsync(force: false);
		}
		CheckFullscreenOcclusion();
	}

	private static string OcclusionLevelName(WindowsPlatform.OcclusionLevel level)
	{
		switch (level)
		{
		case WindowsPlatform.OcclusionLevel.Fullscreen:
			return "fullscreen";
		case WindowsPlatform.OcclusionLevel.Maximized:
			return "maximized";
		default:
			return "none";
		}
	}

	private string BuildOcclusionPayload(WindowsPlatform.OcclusionLevel level)
	{
		bool isFullscreen = level == WindowsPlatform.OcclusionLevel.Fullscreen;
		return "{\"occluded\":" + (isFullscreen ? "true" : "false")
			+ ",\"level\":\"" + OcclusionLevelName(level) + "\"}";
	}

	private void CheckFullscreenOcclusion()
	{
		if (!_running)
		{
			return;
		}
		bool hasClients;
		lock (_clientsLock)
		{
			hasClients = _clients.Count > 0;
		}
		if (!hasClients)
		{
			Interlocked.Exchange(ref _occlusionLevel, (int)WindowsPlatform.OcclusionLevel.None);
			return;
		}
		long nowMs = UtcNowMs();
		if (nowMs - Interlocked.Read(ref _lastOcclusionPollMs) < 900)
		{
			return;
		}
		Interlocked.Exchange(ref _lastOcclusionPollMs, nowMs);
		WindowsPlatform.OcclusionLevel nextLevel = WindowsPlatform.GetProcessOcclusionLevel("Antigravity");
		int prev = Interlocked.Exchange(ref _occlusionLevel, (int)nextLevel);
		if (prev != (int)nextLevel)
		{
			BroadcastSse("occlusion", BuildOcclusionPayload(nextLevel));
		}
	}

	private void PollLiveWallpaperAsync(bool force)
	{
		if (!_running)
		{
			return;
		}
		long nowMs = UtcNowMs();
		long lastMs = Interlocked.Read(ref _lastLivePollMs);
		int misses = Volatile.Read(ref _livePollMisses);
		long intervalMs = misses >= 2 ? 15000 : 4000;
		if (!force && nowMs - lastMs < intervalMs)
		{
			return;
		}
		if (Interlocked.Exchange(ref _livePollBusy, 1) == 1)
		{
			return;
		}
		Interlocked.Exchange(ref _lastLivePollMs, nowMs);
		ThreadPool.QueueUserWorkItem(delegate
		{
			try
			{
				if (!_running || !WeLiveQuery.IsWallpaperEngineRunning())
				{
					return;
				}
				string weExe = ResolveWeExePath();
				string weCfgPath = ResolveWeConfigPath();
				if (string.IsNullOrEmpty(weExe) || !File.Exists(weExe) || string.IsNullOrEmpty(weCfgPath) || !File.Exists(weCfgPath))
				{
					return;
				}
				DateTime cfgMtime = File.GetLastWriteTimeUtc(weCfgPath);
				JObj weCfg = ReadJsonObjRetry(weCfgPath, 2);
				string preferred = ResolvePreferredMonitorKey(out _, out int monIdx);
				SelectDesktopSelection(weCfg, preferred, out string matchedKey, out string cfgFile, out _);
				string queryKey = !string.IsNullOrEmpty(matchedKey) ? matchedKey : preferred;
				string livePath = WeLiveQuery.QueryWallpaperPath(weExe, queryKey, monIdx);
				if (string.IsNullOrEmpty(livePath) || string.IsNullOrEmpty(queryKey))
				{
					Interlocked.Increment(ref _livePollMisses);
					return;
				}
				Interlocked.Exchange(ref _livePollMisses, 0);
				string prevLive = CurrentWallpaper.GetLiveOverride(queryKey, cfgMtime);
				CurrentWallpaper.SetLiveOverride(queryKey, livePath, cfgMtime);

				string effectivePrev = !string.IsNullOrEmpty(prevLive) ? prevLive : cfgFile;
				string normNew = NormalizePathSafe(livePath);
				string normPrev = NormalizePathSafe(effectivePrev);
				if (!string.Equals(normNew, normPrev, StringComparison.OrdinalIgnoreCase))
				{
					ScheduleRefresh(50);
				}
			}
			catch
			{
			}
			finally
			{
				Interlocked.Exchange(ref _livePollBusy, 0);
			}
		});
	}

	private static string NormalizePathSafe(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			return "";
		}
		try
		{
			return Path.GetFullPath(path.Trim().Replace('/', Path.DirectorySeparatorChar));
		}
		catch
		{
			return path.Trim();
		}
	}

	private string ResolveWeExePath()
	{
		try
		{
			Paths p = _engine.ResolvePaths();
			if (!string.IsNullOrEmpty(p.Exe) && File.Exists(p.Exe))
			{
				return p.Exe;
			}
		}
		catch
		{
		}
		if (!string.IsNullOrWhiteSpace(_engine.Cfg.WallpaperEnginePath))
		{
			string p = _engine.Cfg.WallpaperEnginePath.Trim();
			if (File.Exists(p))
			{
				return p;
			}
			string cand64 = Path.Combine(p, "wallpaper64.exe");
			if (File.Exists(cand64))
			{
				return cand64;
			}
			string cand32 = Path.Combine(p, "wallpaper32.exe");
			if (File.Exists(cand32))
			{
				return cand32;
			}
		}
		return "";
	}

	private static string FileSignature(string path)
	{
		try
		{
			if (!File.Exists(path))
			{
				return "missing";
			}
			var fi = new FileInfo(path);
			return fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + ":" + fi.Length.ToString(CultureInfo.InvariantCulture);
		}
		catch
		{
			return "missing";
		}
	}

	private string ResolveWeConfigPath()
	{
		try
		{
			Paths p = _engine.ResolvePaths();
			if (!string.IsNullOrEmpty(p.Exe))
			{
				return Path.Combine(Path.GetDirectoryName(p.Exe) ?? "", "config.json");
			}
		}
		catch
		{
		}
		if (!string.IsNullOrWhiteSpace(_engine.Cfg.WallpaperEnginePath))
		{
			string p = _engine.Cfg.WallpaperEnginePath.Trim();
			string dir = File.Exists(p) ? Path.GetDirectoryName(p) : p;
			if (!string.IsNullOrEmpty(dir))
			{
				return Path.Combine(dir, "config.json");
			}
		}
		return "";
	}

	private List<string> AllowedRoots(out List<string> projectDirs)
	{
		var roots = new List<string>();
		projectDirs = new List<string>();
		try
		{
			Paths p = _engine.ResolvePaths();
			if (!string.IsNullOrEmpty(p.Exe))
			{
				string weDir = Path.GetDirectoryName(p.Exe);
				AddDirIfExists(roots, weDir);
				string myProjects = Engine.LocalProjectsDir(p.Exe);
				AddDirIfExists(projectDirs, myProjects);
				AddDirIfExists(roots, myProjects);
			}
			foreach (string w in p.Workshop)
			{
				AddDirIfExists(projectDirs, w);
				AddDirIfExists(roots, w);
			}
		}
		catch
		{
		}
		if (_engine.Cfg.BgVideoAdditionalDirs != null)
		{
			foreach (string d in _engine.Cfg.BgVideoAdditionalDirs)
			{
				AddDirIfExists(projectDirs, d);
				AddDirIfExists(roots, d);
			}
		}
		return roots;
	}

	private static void AddDirIfExists(List<string> list, string dir)
	{
		if (string.IsNullOrWhiteSpace(dir))
		{
			return;
		}
		try
		{
			string full = Path.GetFullPath(dir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			if (Directory.Exists(full) && !list.Any(x => string.Equals(x, full, StringComparison.OrdinalIgnoreCase)))
			{
				list.Add(full);
			}
		}
		catch
		{
		}
	}

	private void RefreshNow()
	{
		if (!_running)
		{
			return;
		}
		if (Interlocked.Exchange(ref _refreshingFlag, 1) == 1)
		{
			Interlocked.Exchange(ref _refreshQueuedFlag, 1);
			return;
		}
		try
		{
			PerformRefresh();
		}
		finally
		{
			Interlocked.Exchange(ref _refreshingFlag, 0);
			if (Interlocked.Exchange(ref _refreshQueuedFlag, 0) == 1 && _running)
			{
				ScheduleRefresh(120);
			}
		}
	}

	private void PerformRefresh()
	{
		try
		{
			string weCfgPath = ResolveWeConfigPath();
			if (string.IsNullOrEmpty(weCfgPath) || !File.Exists(weCfgPath))
			{
				throw new FileNotFoundException("找不到 Wallpaper Engine 的 config.json");
			}
			DateTime cfgMtimeUtc = File.GetLastWriteTimeUtc(weCfgPath);
			JObj weCfg = ReadJsonObjRetry(weCfgPath, 5);
			JObj cache = ReadOptionalJsonObj(_engine.CachePath, 2) ?? new JObj();
			List<string> history = ReadHistoryIds(_engine.HistoryPath);
			List<string> projectDirs;
			List<string> roots = AllowedRoots(out projectDirs);

			string preferredMonitor = ResolvePreferredMonitorKey(out string monitorLabel, out _);
			SelectDesktopSelection(weCfg, preferredMonitor, out string matchedMonitorKey, out string selectedFile, out ActivePlaylistInfo playlist);
			if (string.IsNullOrEmpty(selectedFile))
			{
				throw new Exception("config.json 中没有 selectedwallpapers[].file");
			}

			// Overlay live wallpaper path queried from running Wallpaper Engine (catches WE built-in playlist switches)
			string liveKey = !string.IsNullOrEmpty(matchedMonitorKey) ? matchedMonitorKey : preferredMonitor;
			string liveOverride = CurrentWallpaper.GetLiveOverride(liveKey, cfgMtimeUtc);
			if (!string.IsNullOrEmpty(liveOverride) && File.Exists(liveOverride))
			{
				selectedFile = liveOverride;
			}

			if (string.IsNullOrEmpty(monitorLabel) && !string.IsNullOrEmpty(liveKey))
			{
				monitorLabel = CurrentWallpaper.LabelForKey(liveKey);
			}
			List<CurrentWallpaper.MonitorInfo> connectedNow = CurrentWallpaper.GetConnectedMonitors();
			string displayMonLabel = (connectedNow.Count > 1 || !string.IsNullOrWhiteSpace(_engine.Cfg.BgVideoMonitor))
				? (monitorLabel ?? "")
				: "";

			string selectedFull = Path.GetFullPath(selectedFile.Replace('/', Path.DirectorySeparatorChar));
			string wallpaperDir = Path.GetDirectoryName(selectedFull) ?? "";
			string id = Path.GetFileName(wallpaperDir);
			JObj project = ReadOptionalJsonObj(Path.Combine(wallpaperDir, "project.json"), 1) ?? new JObj();
			JObj cached = cache.Obj(id);

			string type = NormalizeType(project.Str("type"));
			if (type.Length == 0 && cached != null)
			{
				type = NormalizeType(cached.Str("y"));
			}
			if (type.Length == 0)
			{
				type = VideoExts.Contains(Path.GetExtension(selectedFull)) ? "video" : "unknown";
			}

			string title = project.Str("title");
			if (title.Length == 0 && cached != null)
			{
				title = cached.Str("t");
			}
			if (title.Length == 0)
			{
				title = id;
			}

			var desktop = new DesktopInfo
			{
				Id = id,
				Title = title,
				Type = type,
				Skipped = type != "video",
				Reason = null
			};

			bool valid = false;
			string videoPath = "";
			string previewPath = "";

			if (type == "video")
			{
				string candidateVideo = selectedFull;
				if (!VideoExts.Contains(Path.GetExtension(candidateVideo)))
				{
					string pf = project.Str("file");
					if (pf.Length > 0)
					{
						candidateVideo = Path.GetFullPath(Path.Combine(wallpaperDir, pf));
					}
				}
				string failReason;
				if (ValidateMediaFile(candidateVideo, roots, out string safeVideo, out failReason))
				{
					valid = true;
					videoPath = safeVideo;
					previewPath = ResolvePreview(wallpaperDir, project, roots);
					desktop.Skipped = false;
				}
				else
				{
					desktop.Skipped = true;
					desktop.Reason = failReason;
				}
			}

			string broadcastPayload = null;
			HashSet<string> playlistIds = playlist.Active ? playlist.GetFolderIdSet() : null;
			string currentDesktopKey = (desktop.Id ?? "") + "|" + (desktop.Type ?? "") + "|" + (playlist.Active ? ("pl:" + playlist.Name + ":" + playlist.Items.Count) : "");
			string onUnsupported = _engine.Cfg.BgVideoOnUnsupported ?? "keep_last";
			bool needRandom = false;
			HashSet<string> avoidForRandom = null;
			HashSet<string> hardAvoidForRandom = null;
			bool desktopStreamMode = IsDesktopStreamMode();
			bool labelChanged = false;
			lock (_stateLock)
			{
				_desktop = desktop;
				if (!string.Equals(_activeMonitorLabel, displayMonLabel, StringComparison.Ordinal))
				{
					_activeMonitorLabel = displayMonLabel;
					labelChanged = true;
				}
				_activePlaylistName = playlist.Active ? (playlist.Name.Length > 0 ? playlist.Name : "当前播放列表") : "";
				_lastError = "";

				if (desktopStreamMode)
				{
					_lastUnsupportedDesktopKey = "";
					desktop.Skipped = false;
					ActivateStreamLocked(desktop);
				}
				else if (valid)
				{
					_lastUnsupportedDesktopKey = "";
					ActivateLocked(id, title, videoPath, previewPath);
				}
				else if (string.Equals(onUnsupported, "hide", StringComparison.OrdinalIgnoreCase))
				{
					_lastUnsupportedDesktopKey = currentDesktopKey;
					DeactivateLocked();
				}
				else if (string.Equals(onUnsupported, "random_video", StringComparison.OrdinalIgnoreCase))
				{
					bool activeOutsidePlaylist = playlist.Active && _active != null && (string.IsNullOrEmpty(_active.Id) || !playlistIds.Contains(_active.Id));
					if (_active == null || activeOutsidePlaylist || !string.Equals(_lastUnsupportedDesktopKey, currentDesktopKey, StringComparison.Ordinal))
					{
						needRandom = true;
						avoidForRandom = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
						hardAvoidForRandom = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
						PruneFailedDecodeLocked(UtcNowMs());
						foreach (string fid in _failedDecodeIds.Keys)
						{
							avoidForRandom.Add(fid);
							hardAvoidForRandom.Add(fid);
						}
						if (_active != null && !string.IsNullOrEmpty(_active.Id))
						{
							avoidForRandom.Add(_active.Id);
						}
					}
				}
				else
				{
					if (playlist.Active && _active != null && (string.IsNullOrEmpty(_active.Id) || !playlistIds.Contains(_active.Id)))
					{
						DeactivateLocked();
					}
					if (_active == null)
					{
						if (TryFindHistoryFallback(history, cache, projectDirs, roots, playlistIds, out string fid, out string ftitle, out string fvideo, out string fpreview))
						{
							ActivateLocked(fid, ftitle, fvideo, fpreview);
						}
						else
						{
							DeactivateLocked();
						}
					}
				}
			}

			if (needRandom)
			{
				string rid, rtitle, rvideo, rpreview;
				bool picked = playlist.Active
					? TryPickRandomVideoFromPlaylist(playlist, cache, roots, avoidForRandom, hardAvoidForRandom, out rid, out rtitle, out rvideo, out rpreview)
					: TryPickRandomVideo(cache, projectDirs, roots, avoidForRandom, out rid, out rtitle, out rvideo, out rpreview);
				lock (_stateLock)
				{
					_lastUnsupportedDesktopKey = currentDesktopKey;
					if (picked)
					{
						ActivateLocked(rid, rtitle, rvideo, rpreview);
					}
					else if (playlist.Active)
					{
						// Never leak a video from outside the active playlist
						if (_active != null && (string.IsNullOrEmpty(_active.Id) || !playlistIds.Contains(_active.Id)))
						{
							DeactivateLocked();
						}
					}
					else if (_active == null && TryFindHistoryFallback(history, cache, projectDirs, roots, null, out string fid, out string ftitle, out string fvideo, out string fpreview))
					{
						ActivateLocked(fid, ftitle, fvideo, fpreview);
					}
				}
			}

			lock (_stateLock)
			{
				string nextJson = Json.Write(BuildCurrentJObjLocked(), pretty: false);
				if (nextJson != _lastCurrentJson)
				{
					_lastCurrentJson = nextJson;
					broadcastPayload = nextJson;
				}
			}

			if (broadcastPayload != null)
			{
				BroadcastSse("wallpaper", broadcastPayload);
				RaiseStateChanged();
			}
			else if (labelChanged)
			{
				RaiseStateChanged();
			}
		}
		catch (Exception ex)
		{
			lock (_stateLock)
			{
				_lastError = ex.Message;
			}
		}
	}

	private string ResolvePreferredMonitorKey(out string label, out int monitorIndex)
	{
		label = "";
		monitorIndex = -1;
		try
		{
			string configured = (_engine.Cfg.BgVideoMonitor ?? "").Trim();
			string normConfigured = CurrentWallpaper.NormalizeKey(configured);
			List<CurrentWallpaper.MonitorInfo> connected = CurrentWallpaper.GetConnectedMonitors();

			// 1. Honor explicit user-selected monitor if connected
			if (!string.IsNullOrEmpty(normConfigured) && normConfigured != "primary" && normConfigured != "auto")
			{
				CurrentWallpaper.MonitorInfo match = connected.FirstOrDefault(m =>
					string.Equals(CurrentWallpaper.NormalizeKey(m.DeviceKey), normConfigured, StringComparison.Ordinal));
				if (match != null)
				{
					label = match.Label;
					monitorIndex = match.Index;
					return match.DeviceKey;
				}
			}

			// 2. Auto-follow Windows Primary Monitor
			CurrentWallpaper.MonitorInfo primary = connected.FirstOrDefault(m => m.IsPrimary) ?? connected.FirstOrDefault();
			if (primary != null)
			{
				label = primary.Label;
				monitorIndex = primary.Index;
				return primary.DeviceKey;
			}

			// 3. Fallback to CurrentWallpapers() when EnumDisplayDevices returns empty
			List<CurrentWallpaper.Item> curItems = _engine.CurrentWallpapers();
			if (curItems != null && curItems.Count > 0)
			{
				CurrentWallpaper.Item pick = curItems.FirstOrDefault(i => i.IsPrimary)
					?? curItems.FirstOrDefault(i => !string.IsNullOrEmpty(i.MonitorKey) && i.MonitorKey.StartsWith("//?/", StringComparison.Ordinal))
					?? curItems[0];
				label = pick.Monitor ?? "";
				return pick.MonitorKey ?? "";
			}
		}
		catch
		{
		}
		return "";
	}

	private System.Drawing.Rectangle? ResolveTargetMonitorBounds()
	{
		try
		{
			string configured = (_engine.Cfg.BgVideoMonitor ?? "").Trim();
			string normConfigured = CurrentWallpaper.NormalizeKey(configured);
			List<CurrentWallpaper.MonitorInfo> connected = CurrentWallpaper.GetConnectedMonitors();
			if (connected.Count == 0)
			{
				return null;
			}
			CurrentWallpaper.MonitorInfo chosen = null;
			if (!string.IsNullOrEmpty(normConfigured) && normConfigured != "primary" && normConfigured != "auto")
			{
				chosen = connected.FirstOrDefault(m =>
					string.Equals(CurrentWallpaper.NormalizeKey(m.DeviceKey), normConfigured, StringComparison.Ordinal));
			}
			chosen ??= connected.FirstOrDefault(m => m.IsPrimary) ?? connected[0];
			if (chosen != null && chosen.Bounds.Width > 0 && chosen.Bounds.Height > 0)
			{
				return chosen.Bounds;
			}
		}
		catch
		{
		}
		return null;
	}

	private ActivePlaylistInfo ReadCurrentPlaylist()
	{
		try
		{
			string weCfgPath = ResolveWeConfigPath();
			if (!string.IsNullOrEmpty(weCfgPath) && File.Exists(weCfgPath))
			{
				JObj weCfg = ReadJsonObjRetry(weCfgPath, 3);
				SelectDesktopSelection(weCfg, ResolvePreferredMonitorKey(out _, out _), out _, out _, out ActivePlaylistInfo pl);
				return pl;
			}
		}
		catch
		{
		}
		return new ActivePlaylistInfo();
	}

	private static void SelectDesktopSelection(JObj root, string preferredMonitorKey, out string matchedKey, out string selectedFile, out ActivePlaylistInfo playlist)
	{
		matchedKey = "";
		selectedFile = "";
		playlist = new ActivePlaylistInfo();
		if (root == null)
		{
			return;
		}
		string normPref = CurrentWallpaper.NormalizeKey(preferredMonitorKey);
		var users = new List<string>();
		if (root.Has(Environment.UserName))
		{
			users.Add(Environment.UserName);
		}
		users.AddRange(root.Keys.Where(k => k != Environment.UserName));
		foreach (string u in users)
		{
			JObj userObj = root.Obj(u);
			JObj general = userObj?.Obj("general");
			JObj sel = general?.Obj("wallpaperconfig")?.Obj("selectedwallpapers");
			if (sel == null || sel.Count == 0)
			{
				continue;
			}

			JObj chosen = null;
			if (!string.IsNullOrEmpty(normPref))
			{
				foreach (string key in sel.Keys)
				{
					if (!string.Equals(CurrentWallpaper.NormalizeKey(key), normPref, StringComparison.Ordinal))
					{
						continue;
					}
					JObj candidate = sel.Obj(key);
					if (!string.IsNullOrWhiteSpace(candidate?.Str("file")))
					{
						chosen = candidate;
						matchedKey = key;
						break;
					}
				}
			}
			if (chosen == null)
			{
				foreach (string key in sel.Keys)
				{
					if (!key.StartsWith("//?/", StringComparison.Ordinal))
					{
						continue;
					}
					JObj candidate = sel.Obj(key);
					if (!string.IsNullOrWhiteSpace(candidate?.Str("file")))
					{
						chosen = candidate;
						matchedKey = key;
						break;
					}
				}
			}
			if (chosen == null)
			{
				foreach (string key in sel.Keys)
				{
					JObj candidate = sel.Obj(key);
					if (!string.IsNullOrWhiteSpace(candidate?.Str("file")))
					{
						chosen = candidate;
						matchedKey = key;
						break;
					}
				}
			}
			if (chosen == null)
			{
				continue;
			}

			selectedFile = (chosen.Str("file") ?? "").Trim();
			object rawPl = chosen["playlist"];
			if (rawPl is JObj plObj)
			{
				playlist.Active = true;
				playlist.Name = (plObj.Str("name") ?? "").Trim();
				foreach (string it in plObj.StrList("items"))
				{
					if (!string.IsNullOrWhiteSpace(it))
					{
						playlist.Items.Add(it.Trim());
					}
				}
				if (playlist.Items.Count == 0 && playlist.Name.Length > 0)
				{
					FillPlaylistItemsByName(general, playlist.Name, playlist.Items);
				}
			}
			else if (rawPl is string plName && !string.IsNullOrWhiteSpace(plName))
			{
				playlist.Active = true;
				playlist.Name = plName.Trim();
				FillPlaylistItemsByName(general, playlist.Name, playlist.Items);
			}
			return;
		}
	}

	private static void FillPlaylistItemsByName(JObj general, string name, List<string> target)
	{
		if (general == null || string.IsNullOrWhiteSpace(name))
		{
			return;
		}
		foreach (object o in general.List("playlists"))
		{
			if (o is JObj p && string.Equals((p.Str("name") ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase))
			{
				foreach (string it in p.StrList("items"))
				{
					if (!string.IsNullOrWhiteSpace(it))
					{
						target.Add(it.Trim());
					}
				}
				return;
			}
		}
	}

	private bool TryFindHistoryFallback(
		List<string> history,
		JObj cache,
		List<string> projectDirs,
		List<string> roots,
		HashSet<string> allowedIds,
		out string outId,
		out string outTitle,
		out string outVideo,
		out string outPreview)
	{
		outId = outTitle = outVideo = outPreview = "";
		int start = Math.Max(0, history.Count - HistoryLimit);
		for (int i = history.Count - 1; i >= start; i--)
		{
			string id = history[i];
			if (string.IsNullOrWhiteSpace(id) || id.Contains("/") || id.Contains("\\") || id == "." || id == "..")
			{
				continue;
			}
			if (allowedIds != null && !allowedIds.Contains(id))
			{
				continue;
			}
			foreach (string parent in projectDirs)
			{
				string dir = Path.Combine(parent, id);
				if (!Directory.Exists(dir))
				{
					continue;
				}
				JObj project = ReadOptionalJsonObj(Path.Combine(dir, "project.json"), 1) ?? new JObj();
				JObj cached = cache.Obj(id);
				string declaredType = NormalizeType(project.Str("type"));
				if (declaredType.Length == 0 && cached != null)
				{
					declaredType = NormalizeType(cached.Str("y"));
				}
				if (declaredType.Length > 0 && declaredType != "video")
				{
					continue;
				}

				var candidates = new List<string>();
				string pf = project.Str("file");
				if (pf.Length > 0)
				{
					try { candidates.Add(Path.GetFullPath(Path.Combine(dir, pf))); } catch { }
				}
				try
				{
					foreach (string f in Directory.GetFiles(dir))
					{
						if (VideoExts.Contains(Path.GetExtension(f)))
						{
							candidates.Add(f);
						}
					}
				}
				catch
				{
					continue;
				}

				foreach (string cand in candidates)
				{
					if (!VideoExts.Contains(Path.GetExtension(cand)))
					{
						continue;
					}
					if (ValidateMediaFile(cand, roots, out string safeVideo, out _))
					{
						string title = project.Str("title");
						if (title.Length == 0 && cached != null)
						{
							title = cached.Str("t");
						}
						outId = id;
						outTitle = title.Length > 0 ? title : id;
						outVideo = safeVideo;
						outPreview = ResolvePreview(dir, project, roots);
						return true;
					}
				}
			}
		}
		return false;
	}

	private void PruneFailedDecodeLocked(long nowMs)
	{
		if (_failedDecodeIds.Count == 0)
		{
			return;
		}
		const long TtlMs = 10 * 60 * 1000;
		var expired = new List<string>();
		foreach (var kv in _failedDecodeIds)
		{
			if (nowMs - kv.Value > TtlMs)
			{
				expired.Add(kv.Key);
			}
		}
		foreach (string k in expired)
		{
			_failedDecodeIds.Remove(k);
		}
	}

	/// <summary>
	/// Strictly picks a random video wallpaper from Wallpaper Engine's active playlist items ONLY.
	/// Never falls back to wallpapers outside the playlist.
	/// </summary>
	private bool TryPickRandomVideoFromPlaylist(
		ActivePlaylistInfo playlist,
		JObj cache,
		List<string> roots,
		HashSet<string> avoidIds,
		HashSet<string> hardAvoidIds,
		out string outId,
		out string outTitle,
		out string outVideo,
		out string outPreview)
	{
		outId = outTitle = outVideo = outPreview = "";
		if (playlist == null || !playlist.Active || playlist.Items == null || playlist.Items.Count == 0)
		{
			return false;
		}
		var excluded = new HashSet<string>(_engine.Cfg.ExcludeIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
		var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var candidates = new List<KeyValuePair<string, string>>();
		foreach (string raw in playlist.Items)
		{
			if (string.IsNullOrWhiteSpace(raw))
			{
				continue;
			}
			string full;
			try
			{
				full = Path.GetFullPath(raw.Trim().Replace('/', Path.DirectorySeparatorChar));
			}
			catch
			{
				continue;
			}
			string dir = Path.GetDirectoryName(full) ?? "";
			string id = Path.GetFileName(dir);
			if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(id) || excluded.Contains(id))
			{
				continue;
			}
			if (!seenDirs.Add(dir))
			{
				continue;
			}
			bool extIsVideo = VideoExts.Contains(Path.GetExtension(full));
			bool cacheIsVideo = !extIsVideo && cache?.Obj(id) != null && string.Equals(NormalizeType(cache.Obj(id).Str("y")), "video", StringComparison.Ordinal);
			if (!extIsVideo && !cacheIsVideo)
			{
				continue;
			}
			candidates.Add(new KeyValuePair<string, string>(id, full));
		}
		if (candidates.Count == 0)
		{
			return false;
		}

		// Pass 0: exclude currently playing + decode-failed; Pass 1: exclude only decode-failed (stay strictly inside playlist)
		for (int pass = 0; pass < 2; pass++)
		{
			HashSet<string> skip = pass == 0 ? avoidIds : hardAvoidIds;
			List<KeyValuePair<string, string>> pool = skip != null && skip.Count > 0
				? candidates.Where(kv => !skip.Contains(kv.Key)).ToList()
				: candidates.ToList();
			if (pool.Count == 0)
			{
				continue;
			}
			int tries = Math.Min(pool.Count, 60);
			for (int t = 0; t < tries; t++)
			{
				int idx;
				lock (_rng)
				{
					idx = t + _rng.Next(pool.Count - t);
				}
				KeyValuePair<string, string> pick = pool[idx];
				pool[idx] = pool[t];
				pool[t] = pick;
				if (TryResolveVideoFromPath(pick.Value, cache, roots, out outId, out outTitle, out outVideo, out outPreview))
				{
					return true;
				}
			}
		}
		return false;
	}

	private static bool TryResolveVideoFromPath(
		string itemPath,
		JObj cache,
		List<string> roots,
		out string outId,
		out string outTitle,
		out string outVideo,
		out string outPreview)
	{
		outId = outTitle = outVideo = outPreview = "";
		if (string.IsNullOrWhiteSpace(itemPath))
		{
			return false;
		}
		string full;
		try
		{
			full = Path.GetFullPath(itemPath);
		}
		catch
		{
			return false;
		}
		string dir = Path.GetDirectoryName(full) ?? "";
		string id = Path.GetFileName(dir);
		if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(id) || !Directory.Exists(dir))
		{
			return false;
		}
		JObj project = ReadOptionalJsonObj(Path.Combine(dir, "project.json"), 1) ?? new JObj();
		JObj cached = cache?.Obj(id);
		string declaredType = NormalizeType(project.Str("type"));
		if (declaredType.Length == 0 && cached != null)
		{
			declaredType = NormalizeType(cached.Str("y"));
		}
		if (declaredType.Length > 0 && declaredType != "video")
		{
			return false;
		}
		var candidates = new List<string>();
		if (VideoExts.Contains(Path.GetExtension(full)))
		{
			candidates.Add(full);
		}
		string pf = project.Str("file");
		if (pf.Length > 0)
		{
			try
			{
				string pfull = Path.GetFullPath(Path.Combine(dir, pf));
				if (VideoExts.Contains(Path.GetExtension(pfull)) && !candidates.Contains(pfull, StringComparer.OrdinalIgnoreCase))
				{
					candidates.Add(pfull);
				}
			}
			catch
			{
			}
		}
		foreach (string cand in candidates)
		{
			if (ValidateMediaFile(cand, roots, out string safeVideo, out _))
			{
				string title = project.Str("title");
				if (title.Length == 0 && cached != null)
				{
					title = cached.Str("t");
				}
				outId = id;
				outTitle = title.Length > 0 ? title : id;
				outVideo = safeVideo;
				outPreview = ResolvePreview(dir, project, roots);
				return true;
			}
		}
		return false;
	}

	private bool TryPickRandomVideo(
		JObj cache,
		List<string> projectDirs,
		List<string> roots,
		HashSet<string> avoidIds,
		out string outId,
		out string outTitle,
		out string outVideo,
		out string outPreview)
	{
		outId = outTitle = outVideo = outPreview = "";
		var excluded = new HashSet<string>(_engine.Cfg.ExcludeIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
		var ids = new List<string>();
		if (cache != null)
		{
			foreach (string key in cache.Keys)
			{
				JObj entry = cache.Obj(key);
				if (entry != null && string.Equals(NormalizeType(entry.Str("y")), "video", StringComparison.Ordinal))
				{
					if (!excluded.Contains(key))
					{
						ids.Add(key);
					}
				}
			}
		}
		if (ids.Count == 0)
		{
			foreach (string parent in projectDirs)
			{
				try
				{
					foreach (string dir in Directory.GetDirectories(parent))
					{
						string id = Path.GetFileName(dir);
						if (!string.IsNullOrEmpty(id) && !excluded.Contains(id))
						{
							ids.Add(id);
						}
					}
				}
				catch
				{
				}
			}
		}
		if (ids.Count == 0)
		{
			return false;
		}

		// Try preferred pool (excluding avoidIds) first, then fall back to full pool if only 1 video exists
		for (int pass = 0; pass < 2; pass++)
		{
			List<string> pool = pass == 0 && avoidIds != null && avoidIds.Count > 0
				? ids.Where(x => !avoidIds.Contains(x)).ToList()
				: ids.ToList();
			if (pool.Count == 0)
			{
				continue;
			}
			int tries = Math.Min(pool.Count, 40);
			for (int t = 0; t < tries; t++)
			{
				int idx;
				lock (_rng)
				{
					idx = t + _rng.Next(pool.Count - t);
				}
				string pick = pool[idx];
				pool[idx] = pool[t];
				pool[t] = pick;
				if (TryResolveVideoById(pick, cache, projectDirs, roots, out outId, out outTitle, out outVideo, out outPreview))
				{
					return true;
				}
			}
		}
		return false;
	}

	private static bool TryResolveVideoById(
		string id,
		JObj cache,
		List<string> projectDirs,
		List<string> roots,
		out string outId,
		out string outTitle,
		out string outVideo,
		out string outPreview)
	{
		outId = outTitle = outVideo = outPreview = "";
		if (string.IsNullOrWhiteSpace(id) || id.Contains("/") || id.Contains("\\") || id == "." || id == "..")
		{
			return false;
		}
		foreach (string parent in projectDirs)
		{
			string dir = Path.Combine(parent, id);
			if (!Directory.Exists(dir))
			{
				continue;
			}
			JObj project = ReadOptionalJsonObj(Path.Combine(dir, "project.json"), 1) ?? new JObj();
			JObj cached = cache?.Obj(id);
			string declaredType = NormalizeType(project.Str("type"));
			if (declaredType.Length == 0 && cached != null)
			{
				declaredType = NormalizeType(cached.Str("y"));
			}
			if (declaredType.Length > 0 && declaredType != "video")
			{
				continue;
			}
			var candidates = new List<string>();
			string pf = project.Str("file");
			if (pf.Length > 0)
			{
				try { candidates.Add(Path.GetFullPath(Path.Combine(dir, pf))); } catch { }
			}
			try
			{
				foreach (string f in Directory.GetFiles(dir))
				{
					if (VideoExts.Contains(Path.GetExtension(f)))
					{
						candidates.Add(f);
					}
				}
			}
			catch
			{
				continue;
			}
			foreach (string cand in candidates)
			{
				if (!VideoExts.Contains(Path.GetExtension(cand)))
				{
					continue;
				}
				if (ValidateMediaFile(cand, roots, out string safeVideo, out _))
				{
					string title = project.Str("title");
					if (title.Length == 0 && cached != null)
					{
						title = cached.Str("t");
					}
					outId = id;
					outTitle = title.Length > 0 ? title : id;
					outVideo = safeVideo;
					outPreview = ResolvePreview(dir, project, roots);
					return true;
				}
			}
		}
		return false;
	}

	private static string ResolvePreview(string wallpaperDir, JObj project, List<string> roots)
	{
		string pv = project.Str("preview");
		if (pv.Length > 0)
		{
			try
			{
				string p = Path.GetFullPath(Path.Combine(wallpaperDir, pv));
				if (ValidateMediaFile(p, roots, out string safe, out _))
				{
					return safe;
				}
			}
			catch
			{
			}
		}
		foreach (string n in PreviewCandidates)
		{
			string p = Path.Combine(wallpaperDir, n);
			if (ValidateMediaFile(p, roots, out string safe, out _))
			{
				return safe;
			}
		}
		return "";
	}

	private static bool ValidateMediaFile(string filePath, List<string> roots, out string safePath, out string reason)
	{
		safePath = "";
		reason = "missing-video";
		if (string.IsNullOrWhiteSpace(filePath))
		{
			return false;
		}
		try
		{
			string full = Path.GetFullPath(filePath);
			if (!File.Exists(full))
			{
				reason = "missing-video";
				return false;
			}
			var fi = new FileInfo(full);
			if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
			{
				reason = "unsafe-path";
				return false;
			}
			// Also check parent directories up to root for reparse points
			bool inRoot = false;
			foreach (string root in roots)
			{
				if (IsUnderRoot(full, root))
				{
					if (!HasReparsePointBetween(Path.GetDirectoryName(full), root))
					{
						inRoot = true;
						break;
					}
				}
			}
			if (!inRoot)
			{
				reason = "unsafe-path";
				return false;
			}
			safePath = full;
			reason = null;
			return true;
		}
		catch
		{
			reason = "missing-video";
			return false;
		}
	}

	private static bool IsUnderRoot(string filePath, string root)
	{
		if (string.IsNullOrEmpty(root))
		{
			return false;
		}
		string r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
		return filePath.StartsWith(r, StringComparison.OrdinalIgnoreCase);
	}

	private static bool HasReparsePointBetween(string dir, string root)
	{
		string cur = dir;
		string normRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		int guard = 0;
		while (!string.IsNullOrEmpty(cur) && guard++ < 64)
		{
			try
			{
				var di = new DirectoryInfo(cur);
				if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
				{
					return true;
				}
			}
			catch
			{
				return true;
			}
			if (string.Equals(cur.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normRoot, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			cur = Path.GetDirectoryName(cur);
		}
		return false;
	}

	private void ActivateLocked(string id, string title, string videoPath, string previewPath)
	{
		FileInfo fi;
		try
		{
			fi = new FileInfo(videoPath);
			if (!fi.Exists)
			{
				return;
			}
		}
		catch
		{
			return;
		}

		if (_active != null
			&& _active.Id == id
			&& string.Equals(_active.VideoPath, videoPath, StringComparison.OrdinalIgnoreCase)
			&& _active.MtimeTicks == fi.LastWriteTimeUtc.Ticks
			&& _active.FileSize == fi.Length)
		{
			return;
		}

		int nextRev = _revision + 1;
		_media[nextRev] = new MediaEntry
		{
			VideoPath = videoPath,
			PreviewPath = !string.IsNullOrEmpty(previewPath) && File.Exists(previewPath) ? previewPath : null
		};
		_mediaOrder.Enqueue(nextRev);
		while (_mediaOrder.Count > MaxMediaRevisions)
		{
			int old = _mediaOrder.Dequeue();
			_media.Remove(old);
		}

		_revision = nextRev;
		string baseUrl = "http://127.0.0.1:" + _listeningPort;
		_active = new ActiveInfo
		{
			Id = id,
			Title = string.IsNullOrEmpty(title) ? id : title,
			Type = "video",
			VideoPath = videoPath,
			PreviewPath = _media[nextRev].PreviewPath,
			Url = baseUrl + "/media/" + nextRev + "/video",
			PreviewUrl = _media[nextRev].PreviewPath != null ? baseUrl + "/preview/" + nextRev : null,
			UpdatedAt = UtcNowMs(),
			MtimeTicks = fi.LastWriteTimeUtc.Ticks,
			FileSize = fi.Length
		};
	}

	private void ActivateStreamLocked(DesktopInfo desktop)
	{
		if (_streamSessionId <= 0)
		{
			_streamSessionId = 1;
		}
		string streamUrl = "http://127.0.0.1:" + _listeningPort + "/stream/desktop?m=" + _streamSessionId;
		string id = desktop != null && !string.IsNullOrEmpty(desktop.Id) ? desktop.Id : "desktop-live";
		string title = desktop != null && !string.IsNullOrEmpty(desktop.Title) ? desktop.Title : "桌面实时镜像";
		if (_active != null && _active.Type == "stream" && _active.Url == streamUrl)
		{
			// Keep the live MJPEG stream running smoothly without reconnecting on wallpaper switches
			_active.Id = id;
			_active.Title = title;
			return;
		}
		int nextRev = _revision + 1;
		_revision = nextRev;
		_active = new ActiveInfo
		{
			Id = id,
			Title = title,
			Type = "stream",
			VideoPath = null,
			PreviewPath = null,
			Url = streamUrl,
			PreviewUrl = null,
			UpdatedAt = UtcNowMs()
		};
	}

	private void DeactivateLocked()
	{
		_active = null;
		_media.Clear();
		_mediaOrder.Clear();
	}

	private JObj BuildCurrentJObjLocked()
	{
		JObj root = new JObj();
		root["revision"] = _active != null ? _revision : 0;
		if (_active != null)
		{
			JObj a = new JObj();
			a["id"] = _active.Id;
			a["title"] = _active.Title;
			a["type"] = string.IsNullOrEmpty(_active.Type) ? "video" : _active.Type;
			a["url"] = _active.Url;
			a["previewUrl"] = _active.PreviewUrl;
			a["updatedAt"] = _active.UpdatedAt;
			root["active"] = a;
		}
		else
		{
			root["active"] = null;
		}

		if (_desktop != null)
		{
			JObj d = new JObj();
			d["id"] = _desktop.Id;
			d["title"] = _desktop.Title;
			d["type"] = _desktop.Type;
			d["skipped"] = _desktop.Skipped;
			if (!string.IsNullOrEmpty(_desktop.Reason))
			{
				d["reason"] = _desktop.Reason;
			}
			root["desktop"] = d;
		}
		else
		{
			root["desktop"] = null;
		}
		WindowsPlatform.OcclusionLevel curLevel = (WindowsPlatform.OcclusionLevel)Volatile.Read(ref _occlusionLevel);
		root["occluded"] = curLevel == WindowsPlatform.OcclusionLevel.Fullscreen;
		root["occlusionLevel"] = OcclusionLevelName(curLevel);
		return root;
	}

	private JObj BuildSettingsJObj()
	{
		Config cfg = _engine.Cfg;
		JObj o = new JObj();
		o["port"] = ClampPort(cfg.BgVideoPort);
		o["onUnsupported"] = (cfg.BgVideoOnUnsupported == "hide" || cfg.BgVideoOnUnsupported == "random_video") ? cfg.BgVideoOnUnsupported : "keep_last";
		o["onDecodeError"] = (cfg.BgVideoOnDecodeError == "preview" || cfg.BgVideoOnDecodeError == "random_video") ? cfg.BgVideoOnDecodeError : "keep_last";
		o["syncMode"] = cfg.BgVideoSyncMode == "desktop_stream" ? "desktop_stream" : "direct";
		o["monitor"] = (cfg.BgVideoMonitor ?? "").Trim();
		o["streamFps"] = Math.Min(60, Math.Max(5, cfg.BgVideoStreamFps));
		o["streamMaxWidth"] = Math.Min(3840, Math.Max(640, cfg.BgVideoStreamMaxWidth));
		o["streamQuality"] = Math.Min(95, Math.Max(40, cfg.BgVideoStreamQuality));
		o["blurPx"] = Math.Round(cfg.BgVideoBlurPx, 2);
		o["sidebarBlurPx"] = Math.Round(cfg.BgVideoSidebarBlurPx, 2);
		o["cardBlurPx"] = Math.Round(cfg.BgVideoCardBlurPx, 2);
		o["brightness"] = Math.Round(cfg.BgVideoBrightness, 3);
		o["canvasAlpha"] = Math.Round(cfg.BgVideoCanvasAlpha, 3);
		o["sidebarAlpha"] = Math.Round(cfg.BgVideoSidebarAlpha, 3);
		o["auxAlpha"] = Math.Round(cfg.BgVideoAuxAlpha, 3);
		o["cardAlpha"] = Math.Round(cfg.BgVideoCardAlpha, 3);
		o["fadeMs"] = cfg.BgVideoFadeMs;
		o["pauseWhenHidden"] = cfg.BgVideoPauseWhenHidden;
		o["additionalWallpaperDirs"] = (cfg.BgVideoAdditionalDirs ?? new List<string>()).Cast<object>().ToList();
		return o;
	}

	private JObj BuildHealthJObjLocked()
	{
		JObj o = new JObj();
		o["ok"] = string.IsNullOrEmpty(_lastError);
		o["revision"] = _active != null ? _revision : 0;
		o["hasActive"] = _active != null;
		o["desktopType"] = _desktop != null ? _desktop.Type : null;
		o["lastError"] = string.IsNullOrEmpty(_lastError) ? null : _lastError;
		o["uptimeMs"] = Math.Max(0, UtcNowMs() - _startedAtMs);
		o["serverTime"] = UtcNowMs();
		o["host"] = "WERandom";
		return o;
	}

	// ---- HTTP / SSE server ----

	private void AcceptLoop()
	{
		while (_running)
		{
			TcpClient client;
			try
			{
				client = _listener.AcceptTcpClient();
			}
			catch
			{
				if (!_running)
				{
					return;
				}
				continue;
			}
			ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
		}
	}

	private void HandleClient(TcpClient client)
	{
		bool keepOpenForSse = false;
		try
		{
			if (!(client.Client.RemoteEndPoint is IPEndPoint ep) || !IPAddress.IsLoopback(ep.Address))
			{
				return;
			}
			client.ReceiveTimeout = 5000;
			client.SendTimeout = 30000;
			NetworkStream stream = client.GetStream();

			if (!ReadHttpRequest(stream, out string method, out string rawTarget, out Dictionary<string, string> headers, out byte[] body))
			{
				return;
			}

			headers.TryGetValue("origin", out string origin);
			string corsHeaders = BuildCorsHeaders(origin);

			if (!string.IsNullOrEmpty(origin) && !IsLocalOrigin(origin))
			{
				WriteJson(stream, method, "403 Forbidden", corsHeaders, "{\"error\":\"仅允许本地前端 Origin\"}");
				return;
			}
			if (method == "OPTIONS")
			{
				WriteSimple(stream, "204 No Content", corsHeaders + "Cache-Control: no-store\r\nContent-Length: 0\r\n");
				return;
			}
			if (method != "GET" && method != "HEAD" && method != "POST")
			{
				WriteJson(stream, method, "405 Method Not Allowed", corsHeaders + "Allow: GET, HEAD, POST, OPTIONS\r\n", "{\"error\":\"不支持的请求方法\"}");
				return;
			}

			string pathname = rawTarget;
			int q = pathname.IndexOf('?');
			if (q >= 0)
			{
				pathname = pathname.Substring(0, q);
			}

			if (pathname == "/api/current" && method != "POST")
			{
				string json;
				lock (_stateLock)
				{
					json = Json.Write(BuildCurrentJObjLocked(), pretty: false);
				}
				WriteJson(stream, method, "200 OK", corsHeaders, json);
				return;
			}

			if (pathname == "/api/health" && method != "POST")
			{
				string json;
				lock (_stateLock)
				{
					json = Json.Write(BuildHealthJObjLocked(), pretty: false);
				}
				WriteJson(stream, method, "200 OK", corsHeaders, json);
				return;
			}

			if (pathname == "/api/settings")
			{
				if (method == "POST")
				{
					HandleSettingsPost(stream, corsHeaders, body);
				}
				else
				{
					WriteJson(stream, method, "200 OK", corsHeaders, Json.Write(BuildSettingsJObj(), pretty: false));
				}
				return;
			}

			if (pathname == "/api/random" && method == "POST")
			{
				string excludeId = null;
				bool markDecodeError = false;
				if (body != null && body.Length > 0 && body.Length <= 65536)
				{
					try
					{
						JObj p = Json.ParseObj(Encoding.UTF8.GetString(body));
						excludeId = p.Str("excludeId");
						markDecodeError = p.Bool("decodeError", false);
					}
					catch
					{
					}
				}
				bool ok = SwitchToRandomVideo(excludeId, markDecodeError);
				if (!ok)
				{
					WriteJson(stream, method, "404 Not Found", corsHeaders, "{\"error\":\"没有找到可用的随机视频壁纸\"}");
					return;
				}
				string json;
				lock (_stateLock)
				{
					json = Json.Write(BuildCurrentJObjLocked(), pretty: false);
				}
				WriteJson(stream, method, "200 OK", corsHeaders, json);
				return;
			}

			if (pathname == "/stream/desktop" && method == "GET")
			{
				client.NoDelay = true;
				client.SendTimeout = 10000;
				lock (_mediaSocketsLock)
				{
					_mediaSockets.Add(client);
				}
				try
				{
					ServeDesktopMjpeg(stream, corsHeaders);
				}
				finally
				{
					lock (_mediaSocketsLock)
					{
						_mediaSockets.Remove(client);
					}
				}
				return;
			}

			if (pathname == "/api/events" && method == "GET")
			{
				keepOpenForSse = true;
				HandleSse(client, stream, corsHeaders);
				return;
			}

			Match vm = VideoRouteRe.Match(pathname);
			Match pm = vm.Success ? null : PreviewRouteRe.Match(pathname);
			if ((vm.Success || (pm != null && pm.Success)) && method != "POST")
			{
				int rev = int.Parse((vm.Success ? vm : pm).Groups[1].Value, CultureInfo.InvariantCulture);
				string filePath = null;
				lock (_stateLock)
				{
					if (_media.TryGetValue(rev, out MediaEntry entry))
					{
						filePath = vm.Success ? entry.VideoPath : entry.PreviewPath;
					}
				}
				if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
				{
					WriteJson(stream, method, "404 Not Found", corsHeaders, "{\"error\":\"revision 不存在、已过期或没有预览图\"}");
					return;
				}
				headers.TryGetValue("range", out string rangeHeader);
				// Video playback pauses reading once the browser buffer fills; do not abort on 30s write timeout.
				client.SendTimeout = 0;
				lock (_mediaSocketsLock)
				{
					_mediaSockets.Add(client);
				}
				try
				{
					ServeMediaFile(stream, method, corsHeaders, filePath, rangeHeader);
				}
				finally
				{
					lock (_mediaSocketsLock)
					{
						_mediaSockets.Remove(client);
					}
				}
				return;
			}

			WriteJson(stream, method, "404 Not Found", corsHeaders, "{\"error\":\"接口不存在\"}");
		}
		catch
		{
		}
		finally
		{
			if (!keepOpenForSse)
			{
				try { client.Close(); } catch { }
			}
		}
	}

	private void HandleSettingsPost(NetworkStream stream, string corsHeaders, byte[] body)
	{
		try
		{
			if (body.Length > 65536)
			{
				WriteJson(stream, "POST", "400 Bad Request", corsHeaders, "{\"error\":\"设置请求体过大\"}");
				return;
			}
			string text = Encoding.UTF8.GetString(body);
			JObj patch = Json.ParseObj(text);
			Config cfg = _engine.Cfg;
			if (patch.Has("port"))
			{
				int reqPort = patch.Int("port", cfg.BgVideoPort);
				if (reqPort != cfg.BgVideoPort)
				{
					WriteJson(stream, "POST", "409 Conflict", corsHeaders, "{\"error\":\"端口请在 WERandom 设置界面中修改\"}");
					return;
				}
			}

			bool needRefresh = false;
			if (patch.Has("onUnsupported"))
			{
				string v = patch.Str("onUnsupported");
				if (v != "keep_last" && v != "hide" && v != "random_video")
				{
					throw new Exception("设置项格式或范围无效：onUnsupported");
				}
				cfg.BgVideoOnUnsupported = v;
				lock (_stateLock)
				{
					_lastUnsupportedDesktopKey = "";
				}
				needRefresh = true;
			}
			if (patch.Has("onDecodeError"))
			{
				string v = patch.Str("onDecodeError");
				if (v != "keep_last" && v != "preview" && v != "random_video")
				{
					throw new Exception("设置项格式或范围无效：onDecodeError");
				}
				cfg.BgVideoOnDecodeError = v;
			}
			if (patch.Has("syncMode"))
			{
				string v = patch.Str("syncMode");
				if (v != "direct" && v != "desktop_stream")
				{
					throw new Exception("设置项格式或范围无效：syncMode");
				}
				cfg.BgVideoSyncMode = v;
				lock (_stateLock)
				{
					_streamWarning = "";
					if (v == "desktop_stream")
					{
						_streamSessionId++;
					}
				}
				if (v != "desktop_stream")
				{
					CloseAllMediaSockets();
				}
				needRefresh = true;
			}
			if (patch.Has("monitor"))
			{
				cfg.BgVideoMonitor = (patch.Str("monitor") ?? "").Trim();
				Interlocked.Increment(ref _captureTargetVersion);
				Interlocked.Exchange(ref _lastLivePollMs, 0);
				lock (_stateLock)
				{
					_lastUnsupportedDesktopKey = "";
				}
				needRefresh = true;
			}
			if (patch.Has("streamFps"))
			{
				int v = patch.Int("streamFps", -1);
				if (v < 5 || v > 60)
				{
					throw new Exception("设置项格式或范围无效：streamFps");
				}
				cfg.BgVideoStreamFps = v;
			}
			if (patch.Has("streamMaxWidth"))
			{
				int v = patch.Int("streamMaxWidth", -1);
				if (v < 640 || v > 3840)
				{
					throw new Exception("设置项格式或范围无效：streamMaxWidth");
				}
				cfg.BgVideoStreamMaxWidth = v;
			}
			if (patch.Has("streamQuality"))
			{
				int v = patch.Int("streamQuality", -1);
				if (v < 40 || v > 95)
				{
					throw new Exception("设置项格式或范围无效：streamQuality");
				}
				cfg.BgVideoStreamQuality = v;
			}
			if (patch.Has("blurPx"))
			{
				double v = patch.Num("blurPx", -1);
				if (double.IsNaN(v) || v < 0 || v > 40)
				{
					throw new Exception("设置项格式或范围无效：blurPx");
				}
				cfg.BgVideoBlurPx = v;
			}
			if (patch.Has("sidebarBlurPx"))
			{
				double v = patch.Num("sidebarBlurPx", -1);
				if (double.IsNaN(v) || v < 0 || v > 40)
				{
					throw new Exception("设置项格式或范围无效：sidebarBlurPx");
				}
				cfg.BgVideoSidebarBlurPx = v;
			}
			if (patch.Has("cardBlurPx"))
			{
				double v = patch.Num("cardBlurPx", -1);
				if (double.IsNaN(v) || v < 0 || v > 40)
				{
					throw new Exception("设置项格式或范围无效：cardBlurPx");
				}
				cfg.BgVideoCardBlurPx = v;
			}
			if (patch.Has("brightness"))
			{
				double v = patch.Num("brightness", -1);
				if (double.IsNaN(v) || v < 0.1 || v > 2.0)
				{
					throw new Exception("设置项格式或范围无效：brightness");
				}
				cfg.BgVideoBrightness = v;
			}
			if (patch.Has("canvasAlpha"))
			{
				double v = patch.Num("canvasAlpha", -1);
				if (double.IsNaN(v) || v < 0 || v > 1)
				{
					throw new Exception("设置项格式或范围无效：canvasAlpha");
				}
				cfg.BgVideoCanvasAlpha = v;
			}
			if (patch.Has("sidebarAlpha"))
			{
				double v = patch.Num("sidebarAlpha", -1);
				if (double.IsNaN(v) || v < 0 || v > 1)
				{
					throw new Exception("设置项格式或范围无效：sidebarAlpha");
				}
				cfg.BgVideoSidebarAlpha = v;
			}
			if (patch.Has("auxAlpha"))
			{
				double v = patch.Num("auxAlpha", -1);
				if (double.IsNaN(v) || v < 0 || v > 1)
				{
					throw new Exception("设置项格式或范围无效：auxAlpha");
				}
				cfg.BgVideoAuxAlpha = v;
			}
			if (patch.Has("cardAlpha"))
			{
				double v = patch.Num("cardAlpha", -1);
				if (double.IsNaN(v) || v < 0 || v > 1)
				{
					throw new Exception("设置项格式或范围无效：cardAlpha");
				}
				cfg.BgVideoCardAlpha = v;
			}
			if (patch.Has("fadeMs"))
			{
				int v = patch.Int("fadeMs", -1);
				if (v < 0 || v > 5000)
				{
					throw new Exception("设置项格式或范围无效：fadeMs");
				}
				cfg.BgVideoFadeMs = v;
			}
			if (patch.Has("pauseWhenHidden"))
			{
				cfg.BgVideoPauseWhenHidden = patch.Bool("pauseWhenHidden", cfg.BgVideoPauseWhenHidden);
			}
			if (patch.Has("additionalWallpaperDirs"))
			{
				cfg.BgVideoAdditionalDirs = patch.StrList("additionalWallpaperDirs")
					.Where(s => !string.IsNullOrWhiteSpace(s))
					.Take(32)
					.ToList();
				needRefresh = true;
			}

			cfg.Save(_engine.ConfigPath);
			string updatedJson = Json.Write(BuildSettingsJObj(), pretty: false);
			WriteJson(stream, "POST", "200 OK", corsHeaders, updatedJson);
			BroadcastSse("settings", updatedJson);
			SettingsChanged?.Invoke();
			if (needRefresh)
			{
				RefreshAsync();
				PollLiveWallpaperAsync(force: true);
			}
		}
		catch (Exception ex)
		{
			JObj err = new JObj();
			err["error"] = ex.Message;
			WriteJson(stream, "POST", "400 Bad Request", corsHeaders, Json.Write(err, pretty: false));
		}
	}

	private void HandleSse(TcpClient tcp, NetworkStream stream, string corsHeaders)
	{
		var client = new SseClient { Tcp = tcp, Stream = stream };
		try
		{
			tcp.SendTimeout = 10000;
			string head = "HTTP/1.1 200 OK\r\n"
				+ corsHeaders
				+ "Content-Type: text/event-stream; charset=utf-8\r\n"
				+ "Cache-Control: no-cache, no-store\r\n"
				+ "Connection: keep-alive\r\n"
				+ "X-Accel-Buffering: no\r\n\r\n";
			string currentJson;
			lock (_stateLock)
			{
				currentJson = Json.Write(BuildCurrentJObjLocked(), pretty: false);
			}
			string settingsJson = Json.Write(BuildSettingsJObj(), pretty: false);
			string occlusionJson = BuildOcclusionPayload((WindowsPlatform.OcclusionLevel)Volatile.Read(ref _occlusionLevel));
			string initPayload = head
				+ "retry: 1000\n\n"
				+ "event: wallpaper\ndata: " + currentJson + "\n\n"
				+ "event: settings\ndata: " + settingsJson + "\n\n"
				+ "event: occlusion\ndata: " + occlusionJson + "\n\n";
			byte[] bytes = Encoding.UTF8.GetBytes(initPayload);
			lock (client.WriteLock)
			{
				stream.Write(bytes, 0, bytes.Length);
				stream.Flush();
			}
			lock (_clientsLock)
			{
				if (!_running)
				{
					CloseSseClient(client);
					return;
				}
				_clients.Add(client);
			}
		}
		catch
		{
			CloseSseClient(client);
		}
	}

	private void BroadcastSse(string eventName, string compactJson)
	{
		byte[] bytes = Encoding.UTF8.GetBytes("event: " + eventName + "\ndata: " + compactJson + "\n\n");
		BroadcastRaw(bytes);
	}

	private void SendHeartbeats()
	{
		if (!_running)
		{
			return;
		}
		byte[] bytes = Encoding.UTF8.GetBytes(": heartbeat " + UtcNowMs() + "\n\n");
		BroadcastRaw(bytes);
	}

	private void BroadcastRaw(byte[] bytes)
	{
		List<SseClient> snapshot;
		lock (_clientsLock)
		{
			if (_clients.Count == 0)
			{
				return;
			}
			snapshot = _clients.ToList();
		}
		var dead = new List<SseClient>();
		foreach (SseClient c in snapshot)
		{
			if (c.Closed)
			{
				dead.Add(c);
				continue;
			}
			try
			{
				lock (c.WriteLock)
				{
					c.Stream.Write(bytes, 0, bytes.Length);
					c.Stream.Flush();
				}
			}
			catch
			{
				dead.Add(c);
			}
		}
		if (dead.Count > 0)
		{
			lock (_clientsLock)
			{
				foreach (SseClient c in dead)
				{
					_clients.Remove(c);
				}
			}
			foreach (SseClient c in dead)
			{
				CloseSseClient(c);
			}
		}
	}

	private void CloseAllSseClients()
	{
		List<SseClient> snapshot;
		lock (_clientsLock)
		{
			snapshot = _clients.ToList();
			_clients.Clear();
		}
		foreach (SseClient c in snapshot)
		{
			CloseSseClient(c);
		}
	}

	private void CloseAllMediaSockets()
	{
		List<TcpClient> snapshot;
		lock (_mediaSocketsLock)
		{
			snapshot = _mediaSockets.ToList();
			_mediaSockets.Clear();
		}
		foreach (TcpClient c in snapshot)
		{
			try { c.Close(); } catch { }
		}
	}

	private static void CloseSseClient(SseClient c)
	{
		c.Closed = true;
		try { c.Stream?.Dispose(); } catch { }
		try { c.Tcp?.Close(); } catch { }
	}

	private void ServeDesktopMjpeg(NetworkStream stream, string corsHeaders)
	{
		if (!IsDesktopStreamMode())
		{
			WriteJson(stream, "GET", "409 Conflict", corsHeaders, "{\"error\":\"当前未启用桌面实时镜像模式\"}");
			return;
		}
		string head = "HTTP/1.1 200 OK\r\n"
			+ corsHeaders
			+ "Content-Type: multipart/x-mixed-replace; boundary=werandomframe\r\n"
			+ "Cache-Control: no-cache, no-store\r\n"
			+ "Pragma: no-cache\r\n"
			+ "Connection: close\r\n\r\n";
		byte[] headBytes = Encoding.ASCII.GetBytes(head);
		stream.Write(headBytes, 0, headBytes.Length);
		stream.Flush();

		IntPtr hwnd = IntPtr.Zero;
		int capturedTargetVer = Volatile.Read(ref _captureTargetVersion);
		long lastFindTicks = 0;
		int blackStreak = 0;
		int framesInSec = 0;
		long fpsWindowStart = UtcNowMs();
		long wgcStartedAt = 0;
		bool wgcReceivedFrame = false;
		bool wgcDisabledForHwnd = false;
		byte[] keepaliveBuf = null;
		int keepaliveLen = 0;
		long lastKeepaliveCopyMs = 0;
		long lastSendMs = 0;
		long lastSentTicks = 0;
		double tickFreq = System.Diagnostics.Stopwatch.Frequency;
		byte[] headTmp = new byte[128];
		using var sendBuf = new MemoryStream(196608);
		WgcD3D11Capture wgc = null;
		using var gdiFallback = new DesktopWallpaperCapture.Session();
		bool timerBoosted = false;
		try
		{
			try { timerBoosted = timeBeginPeriod(4) == 0; } catch { }
			while (_running && IsDesktopStreamMode())
			{
				int fps = Math.Min(60, Math.Max(5, _engine.Cfg.BgVideoStreamFps));
				int maxW = Math.Min(3840, Math.Max(640, _engine.Cfg.BgVideoStreamMaxWidth));
				int quality = Math.Min(95, Math.Max(40, _engine.Cfg.BgVideoStreamQuality));

				long nowMs = UtcNowMs();
				int curTargetVer = Volatile.Read(ref _captureTargetVersion);
				if (curTargetVer != capturedTargetVer)
				{
					capturedTargetVer = curTargetVer;
					hwnd = IntPtr.Zero;
					lastFindTicks = 0;
				}
				if (!DesktopWallpaperCapture.IsValidWindow(hwnd) && nowMs - lastFindTicks >= 1500)
				{
					lastFindTicks = nowMs;
					wgc?.Dispose();
					wgc = null;
					wgcDisabledForHwnd = false;
					wgcReceivedFrame = false;
					hwnd = DesktopWallpaperCapture.FindRenderWindow(ResolveTargetMonitorBounds());
					if (hwnd == IntPtr.Zero)
					{
						SetStreamStatus("", "未找到 Wallpaper Engine 渲染窗口（请确认 WE 正在运行）");
					}
					else
					{
						SetStreamStatus("", "");
					}
				}

				if (hwnd == IntPtr.Zero)
				{
					Thread.Sleep(500);
					continue;
				}

				// Prefer WGC + D3D11 GPU shader downscale; fall back cleanly to PrintWindow if WGC cannot attach or stalls
				if (wgc == null && !wgcDisabledForHwnd)
				{
					if (WgcD3D11Capture.TryCreate(hwnd, out WgcD3D11Capture created, out string wgcErr))
					{
						wgc = created;
						wgcStartedAt = nowMs;
						wgcReceivedFrame = false;
						SetStreamStatus("WGC+D3D11", "");
						_engine.Log.Log("桌面镜像已启用 WGC+D3D11（窗口 0x" + wgc.CapturedHwnd.ToString("X") + "）");
					}
					else
					{
						wgcDisabledForHwnd = true;
						SetStreamStatus("PrintWindow", "");
						_engine.Log.Log("WGC 初始化失败，已回退 PrintWindow：" + wgcErr);
					}
				}

				// High-resolution monotonic pacing with slight headroom so 30fps WE isn't beat-throttled below 30fps
				if (lastSentTicks > 0 && fps < 60)
				{
					double minGapTicks = (tickFreq / fps) * (wgc != null ? 0.90 : 0.98);
					long targetTicks = lastSentTicks + (long)minGapTicks;
					while (_running && IsDesktopStreamMode())
					{
						long remainTicks = targetTicks - System.Diagnostics.Stopwatch.GetTimestamp();
						if (remainTicks <= 0)
						{
							break;
						}
						double remainMs = remainTicks * 1000.0 / tickFreq;
						if (remainMs >= 1.8)
						{
							Thread.Sleep(Math.Max(1, (int)remainMs - 1));
						}
						else
						{
							break;
						}
					}
				}

				byte[] jpegBuf = null;
				int jpegLen = 0;
				bool looksBlack = false;
				if (wgc != null)
				{
					if (wgc.TryCaptureNextJpeg(maxW, quality, out jpegBuf, out jpegLen, out looksBlack))
					{
						wgcReceivedFrame = true;
					}
					else
					{
						if (!wgcReceivedFrame && UtcNowMs() - wgcStartedAt > 2500)
						{
							wgc.Dispose();
							wgc = null;
							wgcDisabledForHwnd = true;
							SetStreamStatus("PrintWindow", "");
							_engine.Log.Log("WGC 超过 2.5 秒未收到首帧，已自动回退 PrintWindow");
							continue;
						}
						// If wall is temporarily static, re-send last frame once per second as keepalive, else 1ms high-res poll
						if (keepaliveBuf != null && keepaliveLen > 0 && UtcNowMs() - lastSendMs >= 1000)
						{
							jpegBuf = keepaliveBuf;
							jpegLen = keepaliveLen;
						}
						else
						{
							Thread.Sleep(Math.Max(5, Math.Min(12, 1000 / Math.Max(10, fps * 3))));
							continue;
						}
					}
				}
				else
				{
					byte[] gdiJpeg = gdiFallback.CaptureJpeg(hwnd, maxW, quality, out looksBlack);
					if (gdiJpeg == null || gdiJpeg.Length == 0)
					{
						hwnd = IntPtr.Zero;
						Thread.Sleep(300);
						continue;
					}
					jpegBuf = gdiJpeg;
					jpegLen = gdiJpeg.Length;
				}

				if (looksBlack)
				{
					blackStreak++;
					if (blackStreak >= 3)
					{
						SetStreamWarning("连续抓到黑帧：请检查 WE 后台是否设为「保持运行」，或切回本地直出模式");
					}
				}
				else if (blackStreak > 0)
				{
					blackStreak = 0;
					SetStreamWarning("");
				}

				string partHead = "--werandomframe\r\nContent-Type: image/jpeg\r\nContent-Length: "
					+ jpegLen.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n";
				int headLen = Encoding.ASCII.GetBytes(partHead, 0, partHead.Length, headTmp, 0);
				sendBuf.SetLength(0);
				sendBuf.Write(headTmp, 0, headLen);
				sendBuf.Write(jpegBuf, 0, jpegLen);
				sendBuf.WriteByte(13);
				sendBuf.WriteByte(10);
				stream.Write(sendBuf.GetBuffer(), 0, (int)sendBuf.Length);

				lastSentTicks = System.Diagnostics.Stopwatch.GetTimestamp();
				lastSendMs = UtcNowMs();
				if (jpegBuf != keepaliveBuf && (keepaliveLen == 0 || lastSendMs - lastKeepaliveCopyMs >= 500))
				{
					if (keepaliveBuf == null || keepaliveBuf.Length < jpegLen)
					{
						keepaliveBuf = new byte[Math.Max(jpegLen, 131072)];
					}
					Buffer.BlockCopy(jpegBuf, 0, keepaliveBuf, 0, jpegLen);
					keepaliveLen = jpegLen;
					lastKeepaliveCopyMs = lastSendMs;
				}

				framesInSec++;
				if (lastSendMs - fpsWindowStart >= 2000)
				{
					double measured = framesInSec * 1000.0 / Math.Max(1, lastSendMs - fpsWindowStart);
					framesInSec = 0;
					fpsWindowStart = lastSendMs;
					lock (_stateLock)
					{
						_actualStreamFps = measured;
					}
					RaiseStateChanged();
				}
			}
		}
		finally
		{
			if (timerBoosted)
			{
				try { timeEndPeriod(4); } catch { }
			}
			wgc?.Dispose();
			lock (_stateLock)
			{
				_actualStreamFps = 0;
				_streamEngine = "";
			}
			RaiseStateChanged();
		}
	}

	private void SetStreamStatus(string engineName, string warning)
	{
		bool changed = false;
		lock (_stateLock)
		{
			if (_streamEngine != engineName || _streamWarning != warning)
			{
				_streamEngine = engineName;
				_streamWarning = warning;
				changed = true;
			}
		}
		if (changed)
		{
			RaiseStateChanged();
		}
	}

	private void SetStreamWarning(string warning)
	{
		bool changed = false;
		lock (_stateLock)
		{
			if (_streamWarning != warning)
			{
				_streamWarning = warning;
				changed = true;
			}
		}
		if (changed)
		{
			RaiseStateChanged();
		}
	}

	private void ServeMediaFile(NetworkStream stream, string method, string corsHeaders, string filePath, string rangeHeader)
	{
		FileInfo fi;
		try
		{
			fi = new FileInfo(filePath);
			if (!fi.Exists)
			{
				WriteJson(stream, method, "404 Not Found", corsHeaders, "{\"error\":\"媒体文件不可用\"}");
				return;
			}
		}
		catch
		{
			WriteJson(stream, method, "404 Not Found", corsHeaders, "{\"error\":\"媒体文件不可用\"}");
			return;
		}

		long size = fi.Length;
		string mime = MimeFor(filePath);
		long start = 0;
		long end = Math.Max(0, size - 1);
		bool hasRange = !string.IsNullOrWhiteSpace(rangeHeader);

		if (hasRange)
		{
			Match m = RangeHeaderRe.Match(rangeHeader.Trim());
			if (!m.Success || (m.Groups[1].Length == 0 && m.Groups[2].Length == 0))
			{
				WriteJson(stream, method, "400 Bad Request", corsHeaders, "{\"error\":\"仅支持单个合法 bytes Range\"}");
				return;
			}
			if (m.Groups[1].Length == 0)
			{
				if (!long.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long suffix) || suffix <= 0 || size <= 0)
				{
					WriteSimple(stream, "416 Range Not Satisfiable", corsHeaders + "Content-Range: bytes */" + size + "\r\nContent-Length: 0\r\n");
					return;
				}
				start = Math.Max(0, size - suffix);
				end = size - 1;
			}
			else
			{
				if (!long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out start))
				{
					WriteJson(stream, method, "400 Bad Request", corsHeaders, "{\"error\":\"仅支持单个合法 bytes Range\"}");
					return;
				}
				if (m.Groups[2].Length > 0)
				{
					if (!long.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out end) || end < start)
					{
						WriteJson(stream, method, "400 Bad Request", corsHeaders, "{\"error\":\"仅支持单个合法 bytes Range\"}");
						return;
					}
				}
				else
				{
					end = size - 1;
				}
				if (start >= size || size <= 0)
				{
					WriteSimple(stream, "416 Range Not Satisfiable", corsHeaders + "Content-Range: bytes */" + size + "\r\nContent-Length: 0\r\n");
					return;
				}
				if (end >= size)
				{
					end = size - 1;
				}
			}
		}

		long contentLength = size == 0 ? 0 : (end - start + 1);
		string status = hasRange ? "206 Partial Content" : "200 OK";
		var sb = new StringBuilder();
		sb.Append("HTTP/1.1 ").Append(status).Append("\r\n");
		sb.Append(corsHeaders);
		sb.Append("Content-Type: ").Append(mime).Append("\r\n");
		sb.Append("Accept-Ranges: bytes\r\n");
		sb.Append("Cache-Control: private, no-cache\r\n");
		if (hasRange)
		{
			sb.Append("Content-Range: bytes ").Append(start).Append('-').Append(end).Append('/').Append(size).Append("\r\n");
		}
		sb.Append("Content-Length: ").Append(contentLength).Append("\r\n");
		sb.Append("Connection: close\r\n\r\n");

		byte[] headBytes = Encoding.ASCII.GetBytes(sb.ToString());
		stream.Write(headBytes, 0, headBytes.Length);
		if (method == "HEAD" || contentLength == 0)
		{
			stream.Flush();
			return;
		}

		using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		if (start > 0)
		{
			fs.Seek(start, SeekOrigin.Begin);
		}
		byte[] buf = new byte[65536];
		long remaining = contentLength;
		while (remaining > 0 && _running)
		{
			int toRead = (int)Math.Min(buf.Length, remaining);
			int n = fs.Read(buf, 0, toRead);
			if (n <= 0)
			{
				break;
			}
			stream.Write(buf, 0, n);
			remaining -= n;
		}
		if (_running)
		{
			stream.Flush();
		}
	}

	private static bool ReadHttpRequest(
		NetworkStream stream,
		out string method,
		out string target,
		out Dictionary<string, string> headers,
		out byte[] body)
	{
		method = "";
		target = "";
		headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		body = new byte[0];

		using var all = new MemoryStream();
		byte[] buf = new byte[8192];
		int headEnd = -1;
		while (headEnd < 0 && all.Length < 65536)
		{
			int n = stream.Read(buf, 0, buf.Length);
			if (n <= 0)
			{
				break;
			}
			all.Write(buf, 0, n);
			byte[] data = all.GetBuffer();
			int len = (int)all.Length;
			for (int i = Math.Max(0, len - n - 3); i + 3 < len; i++)
			{
				if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
				{
					headEnd = i;
					break;
				}
			}
		}
		if (headEnd < 0)
		{
			return false;
		}

		byte[] raw = all.ToArray();
		string head = Encoding.ASCII.GetString(raw, 0, headEnd);
		string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
		if (lines.Length == 0)
		{
			return false;
		}
		string[] reqLine = lines[0].Split(' ');
		if (reqLine.Length < 2)
		{
			return false;
		}
		method = reqLine[0].Trim().ToUpperInvariant();
		target = reqLine[1].Trim();

		for (int i = 1; i < lines.Length; i++)
		{
			int colon = lines[i].IndexOf(':');
			if (colon > 0)
			{
				string k = lines[i].Substring(0, colon).Trim();
				string v = lines[i].Substring(colon + 1).Trim();
				headers[k] = v;
			}
		}

		int contentLength = 0;
		if (headers.TryGetValue("content-length", out string cl))
		{
			int.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out contentLength);
		}
		contentLength = Math.Max(0, Math.Min(contentLength, 65537));
		if (contentLength > 0)
		{
			using var ms = new MemoryStream();
			int extra = raw.Length - (headEnd + 4);
			if (extra > 0)
			{
				ms.Write(raw, headEnd + 4, Math.Min(extra, contentLength));
			}
			while (ms.Length < contentLength)
			{
				int n = stream.Read(buf, 0, (int)Math.Min(buf.Length, contentLength - ms.Length));
				if (n <= 0)
				{
					break;
				}
				ms.Write(buf, 0, n);
			}
			body = ms.ToArray();
		}
		return true;
	}

	private static bool IsLocalOrigin(string origin)
	{
		if (string.IsNullOrEmpty(origin) || origin == "null")
		{
			return true;
		}
		if (origin.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
			|| origin.StartsWith("vscode-file://", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}
		if (Uri.TryCreate(origin, UriKind.Absolute, out Uri uri))
		{
			if ((uri.Scheme == "http" || uri.Scheme == "https")
				&& (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
					|| uri.Host == "127.0.0.1"
					|| uri.Host == "::1"
					|| uri.Host == "[::1]"))
			{
				return true;
			}
		}
		return false;
	}

	private static string BuildCorsHeaders(string origin)
	{
		string allowOrigin = !string.IsNullOrEmpty(origin) && IsLocalOrigin(origin) ? origin : "http://127.0.0.1";
		return "Access-Control-Allow-Origin: " + allowOrigin + "\r\n"
			+ "Vary: Origin\r\n"
			+ "Access-Control-Allow-Methods: GET, HEAD, POST, OPTIONS\r\n"
			+ "Access-Control-Allow-Headers: Content-Type, Range\r\n"
			+ "Access-Control-Expose-Headers: Accept-Ranges, Content-Length, Content-Range\r\n"
			+ "X-Content-Type-Options: nosniff\r\n";
	}

	private static void WriteJson(NetworkStream stream, string method, string status, string extraHeaders, string json)
	{
		byte[] bodyBytes = Encoding.UTF8.GetBytes(json);
		string head = "HTTP/1.1 " + status + "\r\n"
			+ extraHeaders
			+ "Content-Type: application/json; charset=utf-8\r\n"
			+ "Cache-Control: no-store\r\n"
			+ "Content-Length: " + bodyBytes.Length + "\r\n"
			+ "Connection: close\r\n\r\n";
		byte[] headBytes = Encoding.ASCII.GetBytes(head);
		stream.Write(headBytes, 0, headBytes.Length);
		if (method != "HEAD")
		{
			stream.Write(bodyBytes, 0, bodyBytes.Length);
		}
		stream.Flush();
	}

	private static void WriteSimple(NetworkStream stream, string status, string headers)
	{
		string head = "HTTP/1.1 " + status + "\r\n" + headers + "Connection: close\r\n\r\n";
		byte[] headBytes = Encoding.ASCII.GetBytes(head);
		stream.Write(headBytes, 0, headBytes.Length);
		stream.Flush();
	}

	private static string MimeFor(string path)
	{
		switch (Path.GetExtension(path).ToLowerInvariant())
		{
		case ".mp4": return "video/mp4";
		case ".webm": return "video/webm";
		case ".gif": return "image/gif";
		case ".png": return "image/png";
		case ".jpg":
		case ".jpeg": return "image/jpeg";
		case ".webp": return "image/webp";
		case ".bmp": return "image/bmp";
		default: return "application/octet-stream";
		}
	}

	// ---- helpers ----

	private static JObj ReadJsonObjRetry(string path, int retries)
	{
		Exception last = null;
		for (int i = 0; i <= retries; i++)
		{
			try
			{
				using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
				string text = sr.ReadToEnd();
				if (text.Length > 0 && text[0] == '\uFEFF')
				{
					text = text.Substring(1);
				}
				return Json.ParseObj(text);
			}
			catch (Exception ex)
			{
				last = ex;
				if (i < retries)
				{
					Thread.Sleep(100);
				}
			}
		}
		throw last ?? new Exception("读取 JSON 失败：" + path);
	}

	private static JObj ReadOptionalJsonObj(string path, int retries)
	{
		if (string.IsNullOrEmpty(path) || !File.Exists(path))
		{
			return null;
		}
		try
		{
			return ReadJsonObjRetry(path, retries);
		}
		catch
		{
			return null;
		}
	}

	private static List<string> ReadHistoryIds(string path)
	{
		var ids = new List<string>();
		if (string.IsNullOrEmpty(path) || !File.Exists(path))
		{
			return ids;
		}
		for (int i = 0; i <= 3; i++)
		{
			try
			{
				using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
				string text = sr.ReadToEnd();
				if (text.Length > 0 && text[0] == '\uFEFF')
				{
					text = text.Substring(1);
				}
				object parsed = Json.Parse(text);
				if (parsed is List<object> list)
				{
					foreach (object item in list)
					{
						string s = ExtractHistoryId(item);
						if (s.Length > 0)
						{
							ids.Add(s);
						}
					}
				}
				else if (parsed is JObj obj)
				{
					foreach (object item in obj.List("history"))
					{
						string s = ExtractHistoryId(item);
						if (s.Length > 0)
						{
							ids.Add(s);
						}
					}
				}
				return ids;
			}
			catch
			{
				if (i < 3)
				{
					Thread.Sleep(100);
				}
			}
		}
		return ids;
	}

	private static string ExtractHistoryId(object item)
	{
		if (item is string s)
		{
			return s.Trim();
		}
		if (item is double || item is int || item is long)
		{
			return Convert.ToString(item, CultureInfo.InvariantCulture);
		}
		if (item is JObj o)
		{
			string id = o.Str("id");
			if (id.Length == 0) id = o.Str("wallpaperId");
			if (id.Length == 0) id = o.Str("wallpaper");
			return id.Trim();
		}
		return "";
	}

	private static string NormalizeType(string value)
	{
		return string.IsNullOrWhiteSpace(value) ? "" : value.Trim().ToLowerInvariant();
	}

	public static int ClampPort(int port)
	{
		return port >= 1024 && port <= 65535 ? port : 28765;
	}

	private static long UtcNowMs()
	{
		return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
	}

	private void RaiseStateChanged()
	{
		try
		{
			StateChanged?.Invoke();
		}
		catch
		{
		}
	}
}
