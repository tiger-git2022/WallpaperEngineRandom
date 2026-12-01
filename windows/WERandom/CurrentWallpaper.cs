using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace WERandom;

/// <summary>
/// What Wallpaper Engine is showing right now, per monitor, read from WE's own config.json
/// (user → general → wallpaperconfig → selectedwallpapers) and overlaid with live
/// <c>-control getWallpaper</c> query results when WE's built-in playlist rotates wallpapers.
/// </summary>
public static class CurrentWallpaper
{
	public sealed class MonitorInfo
	{
		/// <summary>WE-style device path, e.g. //?/DISPLAY#GSM5B8F#...#{guid}</summary>
		public string DeviceKey = "";

		/// <summary>Windows GDI display name, e.g. \\.\DISPLAY1</summary>
		public string DisplayName = "";

		/// <summary>Friendly model name from EDID, e.g. "LG ULTRAGEAR"</summary>
		public string Label = "";

		public bool IsPrimary;

		public Rectangle Bounds;

		public int Index;

		public string DisplayLabel =>
			Label
			+ (Bounds.Width > 0 && Bounds.Height > 0 ? " · " + Bounds.Width + "×" + Bounds.Height : "")
			+ (IsPrimary ? "（Windows 主屏）" : "");
	}

	public sealed class Item
	{
		/// <summary>WE's monitor key, e.g. //?/DISPLAY#AOCA611#...</summary>
		public string MonitorKey = "";

		/// <summary>Short name for the screen, e.g. "AOC 27G2" or "AOC".</summary>
		public string Monitor = "";

		public bool IsPrimary;

		public Rectangle Bounds;

		public string Id = "";

		public string Title = "";

		public string Folder = "";

		public string FilePath = "";

		/// <summary>preview.jpg / .gif / .png in the wallpaper folder, or null.</summary>
		public string PreviewPath;

		public bool IsWorkshop;
	}

	private sealed class LiveOverride
	{
		public string FilePath;
		public DateTime ConfigMtimeUtc;
	}

	private static readonly object Lock = new object();

	private static readonly Dictionary<string, LiveOverride> LiveOverrides = new Dictionary<string, LiveOverride>(StringComparer.OrdinalIgnoreCase);

	private static int _liveVersion;

	private static long _lastRefreshAllMs;

	private static string _cachedPath;

	private static DateTime _cachedTime;

	private static string _cachedActive;

	private static int _cachedLiveVersion = -1;

	private static List<Item> _cached = new List<Item>();

	private static Dictionary<string, string> _monitorNames;

	public static string NormalizeKey(string path)
	{
		return string.IsNullOrWhiteSpace(path) ? "" : path.Trim().Replace('\\', '/').ToLowerInvariant();
	}

	public static string LabelForKey(string monitorKey)
	{
		if (string.IsNullOrWhiteSpace(monitorKey))
		{
			return "";
		}
		return MonitorLabel(monitorKey, MonitorNames());
	}

	public static void SetLiveOverride(string monitorKey, string filePath, DateTime configMtimeUtc)
	{
		string norm = NormalizeKey(monitorKey);
		if (string.IsNullOrEmpty(norm) || string.IsNullOrWhiteSpace(filePath))
		{
			return;
		}
		lock (Lock)
		{
			if (LiveOverrides.TryGetValue(norm, out LiveOverride existing)
				&& string.Equals(existing.FilePath, filePath, StringComparison.OrdinalIgnoreCase)
				&& existing.ConfigMtimeUtc == configMtimeUtc)
			{
				return;
			}
			LiveOverrides[norm] = new LiveOverride { FilePath = filePath, ConfigMtimeUtc = configMtimeUtc };
			_liveVersion++;
		}
	}

	public static string GetLiveOverride(string monitorKey, DateTime configMtimeUtc)
	{
		string norm = NormalizeKey(monitorKey);
		if (string.IsNullOrEmpty(norm))
		{
			return null;
		}
		lock (Lock)
		{
			if (LiveOverrides.TryGetValue(norm, out LiveOverride ov) && ov.ConfigMtimeUtc == configMtimeUtc)
			{
				return ov.FilePath;
			}
		}
		return null;
	}

	/// <summary>Queries live wallpaper paths for all currently connected monitors (rate-limited; safe for worker thread).</summary>
	public static void RefreshLiveOverrides(string weExe, bool force = false)
	{
		if (string.IsNullOrEmpty(weExe) || !File.Exists(weExe) || !WeLiveQuery.IsWallpaperEngineRunning())
		{
			return;
		}
		long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		lock (Lock)
		{
			if (!force && nowMs - _lastRefreshAllMs < 2500)
			{
				return;
			}
			_lastRefreshAllMs = nowMs;
		}
		string cfg = Path.Combine(Path.GetDirectoryName(weExe) ?? "", "config.json");
		if (!File.Exists(cfg))
		{
			return;
		}
		DateTime mtime = File.GetLastWriteTimeUtc(cfg);
		List<Item> items = Read(weExe);
		List<MonitorInfo> connected = GetConnectedMonitors();
		foreach (Item it in items)
		{
			if (string.IsNullOrEmpty(it.MonitorKey))
			{
				continue;
			}
			MonitorInfo mi = connected.FirstOrDefault(m => string.Equals(NormalizeKey(m.DeviceKey), NormalizeKey(it.MonitorKey), StringComparison.Ordinal));
			int idx = mi != null ? mi.Index : -1;
			string live = WeLiveQuery.QueryWallpaperPath(weExe, it.MonitorKey, idx);
			if (!string.IsNullOrEmpty(live))
			{
				SetLiveOverride(it.MonitorKey, live, mtime);
			}
		}
	}

	/// <summary>Returns all connected active physical monitors with Primary flag, bounds, and EDID label.</summary>
	public static List<MonitorInfo> GetConnectedMonitors()
	{
		var result = new List<MonitorInfo>();
		try
		{
			Screen[] screens;
			try
			{
				screens = Screen.AllScreens;
			}
			catch
			{
				screens = Array.Empty<Screen>();
			}
			Dictionary<string, string> names = MonitorNames();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			for (uint a = 0; a < 32; a++)
			{
				var adapter = new DisplayDevice { cb = Marshal.SizeOf(typeof(DisplayDevice)) };
				if (!EnumDisplayDevices(null, a, ref adapter, 0))
				{
					break;
				}
				if ((adapter.StateFlags & Active) == 0)
				{
					continue;
				}
				bool adapterPrimary = (adapter.StateFlags & PrimaryDevice) != 0;
				Screen matchedScreen = null;
				int screenIdx = -1;
				for (int si = 0; si < screens.Length; si++)
				{
					if (string.Equals(screens[si].DeviceName, adapter.DeviceName, StringComparison.OrdinalIgnoreCase))
					{
						matchedScreen = screens[si];
						screenIdx = si;
						break;
					}
				}
				bool isPrimary = adapterPrimary || (matchedScreen != null && matchedScreen.Primary);
				Rectangle bounds = matchedScreen != null ? matchedScreen.Bounds : Rectangle.Empty;

				for (uint m = 0; m < 16; m++)
				{
					var monitor = new DisplayDevice { cb = Marshal.SizeOf(typeof(DisplayDevice)) };
					if (!EnumDisplayDevices(adapter.DeviceName, m, ref monitor, GetDeviceInterfaceName))
					{
						break;
					}
					if ((monitor.StateFlags & Active) != 0 && !string.IsNullOrEmpty(monitor.DeviceID))
					{
						string weKey = monitor.DeviceID.Replace('\\', '/');
						string norm = NormalizeKey(weKey);
						if (!seen.Add(norm))
						{
							continue;
						}
						result.Add(new MonitorInfo
						{
							DeviceKey = weKey,
							DisplayName = adapter.DeviceName ?? "",
							Label = MonitorLabel(weKey, names),
							IsPrimary = isPrimary,
							Bounds = bounds,
							Index = screenIdx >= 0 ? screenIdx : result.Count
						});
					}
				}
			}
		}
		catch
		{
		}

		result.Sort((x, y) =>
		{
			int p = y.IsPrimary.CompareTo(x.IsPrimary);
			if (p != 0) return p;
			int lx = x.Bounds.Left.CompareTo(y.Bounds.Left);
			if (lx != 0) return lx;
			return x.Bounds.Top.CompareTo(y.Bounds.Top);
		});
		return result;
	}

	/// <summary>Current wallpapers; re-reads config.json only when it changed. Never throws.</summary>
	public static List<Item> Read(string weExe)
	{
		try
		{
			if (string.IsNullOrEmpty(weExe))
			{
				return new List<Item>();
			}
			string cfg = Path.Combine(Path.GetDirectoryName(weExe), "config.json");
			if (!File.Exists(cfg))
			{
				return new List<Item>();
			}
			DateTime mtime = File.GetLastWriteTimeUtc(cfg);
			List<MonitorInfo> connected = GetConnectedMonitors();
			var connectedByKey = new Dictionary<string, MonitorInfo>(StringComparer.OrdinalIgnoreCase);
			foreach (MonitorInfo mi in connected)
			{
				string nk = NormalizeKey(mi.DeviceKey);
				if (!connectedByKey.ContainsKey(nk))
				{
					connectedByKey[nk] = mi;
				}
			}
			string activeKey = string.Join("|", connected.Select(m => NormalizeKey(m.DeviceKey) + ":" + (m.IsPrimary ? "P" : "S") + ":" + m.Bounds.Left + "," + m.Bounds.Top + "," + m.Bounds.Width + "x" + m.Bounds.Height));
			int liveVer;
			lock (Lock)
			{
				liveVer = _liveVersion;
				if (cfg == _cachedPath && mtime == _cachedTime && activeKey == _cachedActive && liveVer == _cachedLiveVersion)
				{
					return _cached;
				}
			}

			string text = ReadShared(cfg);
			List<Item> items = Parse(text);
			// WE keeps the wallpaper of every monitor it has ever seen (including legacy Monitor0).
			// When active physical //?/ monitors match, show only those connected physical monitors.
			if (connectedByKey.Count > 0)
			{
				List<Item> hwShown = items.Where(i => i.MonitorKey.StartsWith("//?/", StringComparison.Ordinal) && connectedByKey.ContainsKey(NormalizeKey(i.MonitorKey))).ToList();
				if (hwShown.Count > 0)
				{
					items = hwShown;
				}
				else
				{
					List<Item> shown = items.Where(i => !i.MonitorKey.StartsWith("//?/", StringComparison.Ordinal) || connectedByKey.ContainsKey(NormalizeKey(i.MonitorKey))).ToList();
					if (shown.Count > 0)
					{
						items = shown;
					}
				}
			}

			foreach (Item it in items)
			{
				string nk = NormalizeKey(it.MonitorKey);
				if (connectedByKey.TryGetValue(nk, out MonitorInfo mi))
				{
					it.IsPrimary = mi.IsPrimary;
					it.Bounds = mi.Bounds;
					if (!string.IsNullOrEmpty(mi.Label))
					{
						it.Monitor = mi.Label;
					}
				}
				string liveFile = GetLiveOverride(it.MonitorKey, mtime);
				if (!string.IsNullOrEmpty(liveFile))
				{
					ApplyFileToItem(it, liveFile);
				}
			}

			items.Sort((x, y) =>
			{
				int p = y.IsPrimary.CompareTo(x.IsPrimary);
				if (p != 0) return p;
				int lx = x.Bounds.Left.CompareTo(y.Bounds.Left);
				if (lx != 0) return lx;
				return x.Bounds.Top.CompareTo(y.Bounds.Top);
			});

			lock (Lock)
			{
				_cachedPath = cfg;
				_cachedTime = mtime;
				_cachedActive = activeKey;
				_cachedLiveVersion = liveVer;
				_cached = items;
			}
			return items;
		}
		catch
		{
			lock (Lock)
			{
				return _cached;
			}
		}
	}

	/// <summary>WE may be writing the file; open it with full sharing.</summary>
	private static string ReadShared(string path)
	{
		using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		using var sr = new StreamReader(fs, Encoding.UTF8);
		return sr.ReadToEnd();
	}

	private static List<Item> Parse(string text)
	{
		JObj root = Json.ParseObj(text);
		JObj selected = null;
		// WE keeps one section per Windows user; prefer the current one.
		var users = new List<string>();
		if (root.Has(Environment.UserName))
		{
			users.Add(Environment.UserName);
		}
		users.AddRange(root.Keys.Where(k => k != Environment.UserName));
		foreach (string u in users)
		{
			JObj sel = root.Obj(u)?.Obj("general")?.Obj("wallpaperconfig")?.Obj("selectedwallpapers");
			if (sel != null && sel.Count > 0)
			{
				selected = sel;
				break;
			}
		}
		var list = new List<Item>();
		if (selected == null)
		{
			return list;
		}
		Dictionary<string, string> names = MonitorNames();
		foreach (string key in selected.Keys)
		{
			string file = selected.Obj(key)?.Str("file") ?? "";
			if (file.Length == 0)
			{
				continue;
			}
			var item = new Item
			{
				MonitorKey = key,
				Monitor = MonitorLabel(key, names)
			};
			ApplyFileToItem(item, file);
			list.Add(item);
		}
		return list;
	}

	private static void ApplyFileToItem(Item item, string file)
	{
		string normFile = file.Replace('/', Path.DirectorySeparatorChar);
		string folder = Directory.Exists(normFile) ? normFile : (Path.GetDirectoryName(normFile) ?? "");
		item.FilePath = normFile;
		item.Folder = folder;
		item.Id = Path.GetFileName(folder);
		item.IsWorkshop = folder.Replace('\\', '/').IndexOf("/workshop/content/431960/", StringComparison.OrdinalIgnoreCase) >= 0;
		item.Title = item.Id;
		item.PreviewPath = null;
		try
		{
			string project = Path.Combine(folder, "project.json");
			if (File.Exists(project))
			{
				JObj p = Json.ParseObj(File.ReadAllText(project, Encoding.UTF8));
				string t = p.Str("title");
				if (t.Length > 0)
				{
					item.Title = t;
				}
				string pv = p.Str("preview");
				if (pv.Length > 0 && File.Exists(Path.Combine(folder, pv)))
				{
					item.PreviewPath = Path.Combine(folder, pv);
				}
			}
		}
		catch
		{
		}
		if (item.PreviewPath == null)
		{
			foreach (string n in new[] { "preview.jpg", "preview.gif", "preview.png", "preview.jpeg" })
			{
				string p = Path.Combine(folder, n);
				if (File.Exists(p))
				{
					item.PreviewPath = p;
					break;
				}
			}
		}
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct DisplayDevice
	{
		public int cb;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string DeviceName;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
		public string DeviceString;

		public int StateFlags;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
		public string DeviceID;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
		public string DeviceKey;
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool EnumDisplayDevices(string device, uint index, ref DisplayDevice dd, uint flags);

	private const uint GetDeviceInterfaceName = 1;

	private const int Active = 1;

	private const int PrimaryDevice = 4;

	/// <summary>"//?/DISPLAY#AOCA611#5&amp;..." → friendly name from the monitor's EDID, or the maker code.</summary>
	private static string MonitorLabel(string key, Dictionary<string, string> names)
	{
		string[] parts = key.Split('#');
		string pnp = parts.Length > 1 ? parts[1] : key;
		if (names.TryGetValue(pnp.ToUpperInvariant(), out string name) && name.Length > 0)
		{
			return name;
		}
		string maker = pnp.Length >= 3 ? pnp.Substring(0, 3).ToUpperInvariant() : pnp;
		switch (maker)
		{
		case "DEL": return "Dell";
		case "GSM": return "LG";
		case "SAM": return "三星";
		case "AUS": return "华硕";
		case "ACR": return "宏碁";
		case "BNQ": return "明基";
		case "HWP": return "HP";
		case "LEN": return "联想";
		case "MSI": return "MSI";
		case "AOC": return "AOC";
		default: return pnp;
		}
	}

	/// <summary>PNP id (e.g. AOCA611) → model name from WMI (WmiMonitorID). Cached; empty when WMI fails.</summary>
	private static Dictionary<string, string> MonitorNames()
	{
		if (_monitorNames != null)
		{
			return _monitorNames;
		}
		var d = new Dictionary<string, string>();
		try
		{
			using var searcher = new System.Management.ManagementObjectSearcher("root\\wmi", "SELECT InstanceName, UserFriendlyName, ManufacturerName FROM WmiMonitorID");
			foreach (System.Management.ManagementBaseObject mo in searcher.Get())
			{
				string inst = Convert.ToString(mo["InstanceName"]) ?? "";
				string[] p = inst.Split('\\');
				if (p.Length < 2)
				{
					continue;
				}
				string model = Decode(mo["UserFriendlyName"] as ushort[]);
				if (model.Length > 0)
				{
					d[p[1].ToUpperInvariant()] = model;
				}
			}
		}
		catch
		{
		}
		_monitorNames = d;
		return d;
	}

	private static string Decode(ushort[] chars)
	{
		if (chars == null)
		{
			return "";
		}
		var sb = new StringBuilder();
		foreach (ushort c in chars)
		{
			if (c == 0)
			{
				break;
			}
			sb.Append((char)c);
		}
		return sb.ToString().Trim();
	}
}
