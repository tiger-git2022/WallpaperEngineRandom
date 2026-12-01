using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace WERandom;

public class Config
{
	public string Mode = "grouped";

	public List<Tier> Tiers = new List<Tier>
	{
		new Tier(2.0, 10.0),
		new Tier(4.0, 5.0),
		new Tier(6.0, 3.0),
		new Tier(12.0, 1.0)
	};

	public double OlderWeight = 1.0;

	public int AvoidRecentCount = 5;

	public bool RebalanceMidCycle = true;

	public string Monitors = "all";

	public bool SameOnAllMonitors = true;

	public List<string> IncludeTypes = new List<string>();

	public List<string> ExcludeIds = new List<string>();

	/// <summary>Skip wallpapers that are in a folder of Wallpaper Engine's browser.</summary>
	public bool ExcludeWeFolders = true;

	/// <summary>Also play Wallpaper Engine's local projects (projects\myprojects).</summary>
	public bool IncludeLocalProjects = false;

	public string WallpaperEnginePath = "";

	public List<string> WorkshopPaths = new List<string>();

	public int IntervalMinutes = 20;

	public bool OnlyWhenVisible = true;

	public int IdleMinutes = 0;

	public bool PauseWhenFullscreen = true;

	public bool SwitchWhenWEStarts = true;

	public bool Paused = false;

	/// <summary>Main window: "system" | "light" | "dark".</summary>
	public string Theme = "system";

	/// <summary>Main window background: "mica" | "acrylic" (translucent, blurs what is behind) | "none".</summary>
	public string Backdrop = "mica";

	/// <summary>Acrylic background: opacity (%) of the grey layer over it (dark grey / light grey by theme).</summary>
	public int TintPercent = 20;

	/// <summary>Built-in loopback HTTP/SSE video wallpaper sync service for external web/Electron skins.</summary>
	public bool BgVideoEnabled = true;

	public int BgVideoPort = 28765;

	/// <summary>"keep_last" | "random_video" | "hide" when desktop wallpaper is scene/web.</summary>
	public string BgVideoOnUnsupported = "keep_last";

	/// <summary>"keep_last" | "random_video" | "preview" when browser fails to decode a video.</summary>
	public string BgVideoOnDecodeError = "keep_last";

	/// <summary>"direct" (local .mp4 stream) | "desktop_stream" (live MJPEG capture of Wallpaper Engine window).</summary>
	public string BgVideoSyncMode = "direct";

	/// <summary>"" (auto-follow Windows primary monitor) or WE monitor device key (e.g. //?/DISPLAY#...).</summary>
	public string BgVideoMonitor = "";

	public int BgVideoStreamFps = 24;

	public int BgVideoStreamMaxWidth = 1600;

	public int BgVideoStreamQuality = 78;

	public double BgVideoBlurPx = 3.0;

	public double BgVideoSidebarBlurPx = 14.0;

	public double BgVideoCardBlurPx = 8.0;

	public double BgVideoBrightness = 0.9;

	public double BgVideoCanvasAlpha = 0.72;

	public double BgVideoSidebarAlpha = 0.80;

	public double BgVideoAuxAlpha = 0.85;

	public double BgVideoCardAlpha = 0.88;

	public int BgVideoFadeMs = 400;

	public bool BgVideoPauseWhenHidden = true;

	public List<string> BgVideoAdditionalDirs = new List<string>();

	private static readonly object SaveLock = new object();

	public static Config Load(string path)
	{
		Config config = new Config();
		if (!File.Exists(path))
		{
			return config;
		}
		JObj jObj;
		try
		{
			jObj = Json.ParseObj(File.ReadAllText(path, Encoding.UTF8));
		}
		catch
		{
			return config;
		}
		config.Mode = jObj.Str("mode", config.Mode).ToLowerInvariant();
		if (jObj.Has("tiers"))
		{
			config.Tiers = new List<Tier>();
			foreach (object item in jObj.List("tiers"))
			{
				if (item is JObj jObj2)
				{
					config.Tiers.Add(new Tier(jObj2.Num("maxMonths"), jObj2.Num("weight")));
				}
			}
		}
		config.OlderWeight = jObj.Num("olderWeight", config.OlderWeight);
		config.AvoidRecentCount = jObj.Int("avoidRecentCount", config.AvoidRecentCount);
		config.RebalanceMidCycle = jObj.Bool("rebalanceMidCycle", config.RebalanceMidCycle);
		object obj2 = jObj["monitors"];
		if (obj2 is List<object>)
		{
			config.Monitors = string.Join(",", jObj.StrList("monitors").ToArray());
		}
		else if (obj2 != null)
		{
			config.Monitors = Convert.ToString(obj2, CultureInfo.InvariantCulture);
		}
		config.SameOnAllMonitors = jObj.Bool("sameOnAllMonitors", config.SameOnAllMonitors);
		config.IncludeTypes = (from s in jObj.StrList("includeTypes")
			select s.ToLowerInvariant()).ToList();
		config.ExcludeIds = jObj.StrList("excludeIds");
		config.ExcludeWeFolders = jObj.Bool("excludeWeFolders", config.ExcludeWeFolders);
		config.IncludeLocalProjects = jObj.Bool("includeLocalProjects", config.IncludeLocalProjects);
		config.WallpaperEnginePath = jObj.Str("wallpaperEnginePath");
		config.WorkshopPaths = jObj.StrList("workshopPaths");
		config.IntervalMinutes = Math.Max(1, jObj.Int("intervalMinutes", config.IntervalMinutes));
		config.OnlyWhenVisible = jObj.Bool("onlyWhenVisible", config.OnlyWhenVisible);
		config.IdleMinutes = Math.Max(0, jObj.Int("idleMinutes", config.IdleMinutes));
		config.PauseWhenFullscreen = jObj.Bool("pauseWhenFullscreen", config.PauseWhenFullscreen);
		config.SwitchWhenWEStarts = jObj.Bool("switchWhenWEStarts", config.SwitchWhenWEStarts);
		config.Paused = jObj.Bool("paused");
		config.Theme = jObj.Str("theme", config.Theme);
		config.Backdrop = jObj.Str("backdrop", config.Backdrop);
		config.TintPercent = Math.Min(100, Math.Max(0, jObj.Int("tintPercent", config.TintPercent)));
		JObj bg = jObj.Obj("bgVideo");
		if (bg != null)
		{
			config.BgVideoEnabled = bg.Bool("enabled", config.BgVideoEnabled);
			config.BgVideoPort = BgVideoService.ClampPort(bg.Int("port", config.BgVideoPort));
			string onUnsup = bg.Str("onUnsupported", config.BgVideoOnUnsupported).ToLowerInvariant();
			config.BgVideoOnUnsupported = (onUnsup == "hide" || onUnsup == "random_video") ? onUnsup : "keep_last";
			string onErr = bg.Str("onDecodeError", config.BgVideoOnDecodeError).ToLowerInvariant();
			config.BgVideoOnDecodeError = (onErr == "preview" || onErr == "random_video") ? onErr : "keep_last";
			string syncMode = bg.Str("syncMode", config.BgVideoSyncMode).ToLowerInvariant();
			config.BgVideoSyncMode = syncMode == "desktop_stream" ? "desktop_stream" : "direct";
			config.BgVideoMonitor = (bg.Str("monitor", config.BgVideoMonitor) ?? "").Trim();
			config.BgVideoStreamFps = Math.Min(60, Math.Max(5, bg.Int("streamFps", config.BgVideoStreamFps)));
			config.BgVideoStreamMaxWidth = Math.Min(3840, Math.Max(640, bg.Int("streamMaxWidth", config.BgVideoStreamMaxWidth)));
			config.BgVideoStreamQuality = Math.Min(95, Math.Max(40, bg.Int("streamQuality", config.BgVideoStreamQuality)));
			config.BgVideoBlurPx = ClampDouble(bg.Num("blurPx", config.BgVideoBlurPx), 0.0, 40.0);
			config.BgVideoSidebarBlurPx = ClampDouble(bg.Num("sidebarBlurPx", config.BgVideoSidebarBlurPx), 0.0, 40.0);
			config.BgVideoCardBlurPx = ClampDouble(bg.Num("cardBlurPx", config.BgVideoCardBlurPx), 0.0, 40.0);
			config.BgVideoBrightness = ClampDouble(bg.Num("brightness", config.BgVideoBrightness), 0.1, 2.0);
			config.BgVideoCanvasAlpha = ClampDouble(bg.Num("canvasAlpha", config.BgVideoCanvasAlpha), 0.0, 1.0);
			config.BgVideoSidebarAlpha = ClampDouble(bg.Num("sidebarAlpha", config.BgVideoSidebarAlpha), 0.0, 1.0);
			config.BgVideoAuxAlpha = ClampDouble(bg.Num("auxAlpha", config.BgVideoAuxAlpha), 0.0, 1.0);
			config.BgVideoCardAlpha = ClampDouble(bg.Num("cardAlpha", config.BgVideoCardAlpha), 0.0, 1.0);
			config.BgVideoFadeMs = Math.Min(5000, Math.Max(0, bg.Int("fadeMs", config.BgVideoFadeMs)));
			config.BgVideoPauseWhenHidden = bg.Bool("pauseWhenHidden", config.BgVideoPauseWhenHidden);
			config.BgVideoAdditionalDirs = bg.StrList("additionalWallpaperDirs");
		}
		return config;
	}

	private static double ClampDouble(double v, double min, double max)
	{
		if (double.IsNaN(v) || double.IsInfinity(v))
		{
			return min;
		}
		return Math.Min(max, Math.Max(min, v));
	}

	public void Save(string path)
	{
		JObj jObj = new JObj();
		jObj["_说明"] = "档位：添加时间 <= maxMonths 个月的壁纸每轮出现 weight 次；0 = 不播放。也可以在托盘图标的「设置」里改。";
		jObj["mode"] = Mode;
		List<object> list = new List<object>();
		foreach (Tier item in Tiers.OrderBy((Tier t) => t.MaxMonths))
		{
			JObj jObj2 = new JObj();
			jObj2["maxMonths"] = item.MaxMonths;
			jObj2["weight"] = item.Weight;
			list.Add(jObj2);
		}
		jObj["tiers"] = list;
		jObj["olderWeight"] = OlderWeight;
		jObj["avoidRecentCount"] = AvoidRecentCount;
		jObj["rebalanceMidCycle"] = RebalanceMidCycle;
		jObj["monitors"] = Monitors;
		jObj["sameOnAllMonitors"] = SameOnAllMonitors;
		jObj["includeTypes"] = IncludeTypes.Cast<object>().ToList();
		jObj["excludeIds"] = ExcludeIds.Cast<object>().ToList();
		jObj["excludeWeFolders"] = ExcludeWeFolders;
		jObj["includeLocalProjects"] = IncludeLocalProjects;
		jObj["wallpaperEnginePath"] = WallpaperEnginePath;
		jObj["workshopPaths"] = WorkshopPaths.Cast<object>().ToList();
		jObj["intervalMinutes"] = IntervalMinutes;
		jObj["onlyWhenVisible"] = OnlyWhenVisible;
		jObj["idleMinutes"] = IdleMinutes;
		jObj["pauseWhenFullscreen"] = PauseWhenFullscreen;
		jObj["switchWhenWEStarts"] = SwitchWhenWEStarts;
		jObj["paused"] = Paused;
		jObj["theme"] = Theme;
		jObj["backdrop"] = Backdrop;
		jObj["tintPercent"] = TintPercent;
		JObj bg = new JObj();
		bg["enabled"] = BgVideoEnabled;
		bg["port"] = BgVideoService.ClampPort(BgVideoPort);
		bg["onUnsupported"] = (BgVideoOnUnsupported == "hide" || BgVideoOnUnsupported == "random_video") ? BgVideoOnUnsupported : "keep_last";
		bg["onDecodeError"] = (BgVideoOnDecodeError == "preview" || BgVideoOnDecodeError == "random_video") ? BgVideoOnDecodeError : "keep_last";
		bg["syncMode"] = BgVideoSyncMode == "desktop_stream" ? "desktop_stream" : "direct";
		bg["monitor"] = (BgVideoMonitor ?? "").Trim();
		bg["streamFps"] = Math.Min(60, Math.Max(5, BgVideoStreamFps));
		bg["streamMaxWidth"] = Math.Min(3840, Math.Max(640, BgVideoStreamMaxWidth));
		bg["streamQuality"] = Math.Min(95, Math.Max(40, BgVideoStreamQuality));
		bg["blurPx"] = Math.Round(BgVideoBlurPx, 2);
		bg["sidebarBlurPx"] = Math.Round(BgVideoSidebarBlurPx, 2);
		bg["cardBlurPx"] = Math.Round(BgVideoCardBlurPx, 2);
		bg["brightness"] = Math.Round(BgVideoBrightness, 3);
		bg["canvasAlpha"] = Math.Round(BgVideoCanvasAlpha, 3);
		bg["sidebarAlpha"] = Math.Round(BgVideoSidebarAlpha, 3);
		bg["auxAlpha"] = Math.Round(BgVideoAuxAlpha, 3);
		bg["cardAlpha"] = Math.Round(BgVideoCardAlpha, 3);
		bg["fadeMs"] = Math.Min(5000, Math.Max(0, BgVideoFadeMs));
		bg["pauseWhenHidden"] = BgVideoPauseWhenHidden;
		bg["additionalWallpaperDirs"] = (BgVideoAdditionalDirs ?? new List<string>()).Cast<object>().ToList();
		jObj["bgVideo"] = bg;
		lock (SaveLock)
		{
			string tmp = path + ".tmp";
			File.WriteAllText(tmp, Json.Write(jObj), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
			File.Copy(tmp, path, overwrite: true);
			try { File.Delete(tmp); } catch { }
		}
	}

	public List<int> MonitorList(int count)
	{
		List<int> list = new List<int>();
		if (string.IsNullOrEmpty(Monitors) || Monitors.Trim().ToLowerInvariant() == "all")
		{
			for (int i = 0; i < Math.Max(1, count); i++)
			{
				list.Add(i);
			}
			return list;
		}
		string[] array = Monitors.Split(new char[3] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);
		foreach (string text in array)
		{
			if (int.TryParse(text.Trim(), out var result))
			{
				list.Add(result);
			}
		}
		if (list.Count == 0)
		{
			list.Add(0);
		}
		return list;
	}
}
