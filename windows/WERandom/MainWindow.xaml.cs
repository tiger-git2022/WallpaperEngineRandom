using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;

namespace WERandom;

/// <summary>Main window (WPF-UI): overview, settings, weight tiers, wallpaper preview, tablet / phone sync.</summary>
public partial class MainWindow : FluentWindow
{
	public class TierRow
	{
		public string Months { get; set; }

		public string Weight { get; set; }
	}

	public class PreviewRow
	{
		public string Id { get; set; }

		public string Title { get; set; }

		public string Type { get; set; }

		public string Added { get; set; }

		public string Days { get; set; }

		public string Tier { get; set; }

		public string Weight { get; set; }

		public string Played { get; set; }
	}

	private static readonly string[] PageNames = { "概览", "基本设置", "权重档位", "壁纸预览", "设备同步", "创意工坊" };

	private WorkshopView _workshop;

	private readonly Engine _engine;

	private readonly TrayApp _app;

	private readonly FrameworkElement[] _pages;

	private readonly ObservableCollection<TierRow> _tiers = new ObservableCollection<TierRow>();

	private readonly DispatcherTimer _refresh;

	private bool _previewBusy;

	private bool _previewAgain;

	private int _page;

	private bool _closing;

	private bool _readyToClose;

	public bool IsClosing => _closing;

	public MainWindow(Engine engine, TrayApp app)
	{
		_engine = engine;
		_app = app;
		InitializeComponent();
		_pages = new FrameworkElement[] { PageHome, PageBasic, PageTier, PagePreview, PageDevices, PageWorkshop };
		TierGrid.ItemsSource = _tiers;
		LoadFromConfig();
		_tintSave.Tick += delegate
		{
			_tintSave.Stop();
			try
			{
				_engine.Cfg.Save(_engine.ConfigPath);
			}
			catch
			{
			}
		};
		ApplicationThemeManager.Changed += OnThemeChanged;
		Closed += delegate { ApplicationThemeManager.Changed -= OnThemeChanged; };
		ApplyAppearance();
		_appearanceReady = true;
		SelectPage(0);
		Action onSwitched = () => Dispatcher.BeginInvoke((Action)delegate
		{
			UpdateStatus();
			if (_page == 3)
			{
				RefreshPreview();
			}
		});
		Action onPortrait = () => Dispatcher.BeginInvoke((Action)UpdateDevices);
		Action onUpdate = () => Dispatcher.BeginInvoke((Action)UpdateVersion);
		Action onBgState = () => Dispatcher.BeginInvoke((Action)UpdateBgVideoStatus);
		Action onBgSettings = () => Dispatcher.BeginInvoke((Action)SyncBgVideoControlsFromConfig);
		_app.Switched += onSwitched;
		_app.Portrait.StateChanged += onPortrait;
		_app.UpdateStateChanged += onUpdate;
		_app.BgVideo.StateChanged += onBgState;
		_app.BgVideo.SettingsChanged += onBgSettings;
		// 创意工坊时间线：离开窗口时记下“上次看到这里”
		Deactivated += delegate
		{
			if (!_closing)
			{
				_workshop?.WindowLeft();
			}
		};
		StateChanged += delegate
		{
			if (_closing)
			{
				return;
			}
			if (WindowState == WindowState.Minimized)
			{
				_workshop?.WindowLeft();
			}
			else if (_page == 5)
			{
				_workshop?.SyncHost();
			}
		};
		Closing += OnWindowClosing;
		_refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
		_refresh.Tick += delegate { UpdateStatus(); };
		_refresh.Start();
		Closed += delegate
		{
			_refresh.Stop();
			_tintSave.Stop();
			if (_watching)
			{
				try
				{
					SystemThemeWatcher.UnWatch(this);
				}
				catch
				{
				}
				_watching = false;
			}
			if (_workshop != null)
			{
				try
				{
					PageWorkshop.Child = null;
					_workshop.Shutdown();
				}
				catch
				{
				}
				_workshop = null;
			}
			ClearAnimatedGifs(NowPanel);
			ClearAnimatedGifs(SideThumbs);
			_app.Switched -= onSwitched;
			_app.Portrait.StateChanged -= onPortrait;
			_app.UpdateStateChanged -= onUpdate;
			_app.BgVideo.StateChanged -= onBgState;
			_app.BgVideo.SettingsChanged -= onBgSettings;
		};
		Loaded += delegate
		{
			if (_pendingWatch && !_watching && !_closing)
			{
				_pendingWatch = false;
				try
				{
					SystemThemeWatcher.Watch(this, WindowBackdropType, updateAccents: true);
					_watching = true;
				}
				catch
				{
				}
			}
			UpdateStatus();
			UpdateDevices();
			UpdateVersion();
			UpdateBgVideoStatus();
			if (string.IsNullOrEmpty(_engine.LastTitle))
			{
				ThreadPool.QueueUserWorkItem(delegate
				{
					string title = "";
					try
					{
						title = _engine.LastPlayedTitle();
					}
					catch
					{
					}
					if (title.Length > 0 && string.IsNullOrEmpty(_engine.LastTitle))
					{
						_engine.LastTitle = title;
						Dispatcher.BeginInvoke((Action)UpdateStatus);
					}
				});
			}
		};
	}

	public void SelectPage(int idx)
	{
		if (idx < 0 || idx >= _pages.Length)
		{
			idx = 0;
		}
		_page = idx;
		if (Compact && idx != 5)
		{
			SetCompact(false);
		}
		for (int i = 0; i < _pages.Length; i++)
		{
			_pages[i].Visibility = i == idx ? Visibility.Visible : Visibility.Collapsed;
		}
		foreach (object child in Nav.Children)
		{
			if (child is Wpf.Ui.Controls.Button b)
			{
				b.Appearance = b.Tag?.ToString() == idx.ToString() ? ControlAppearance.Secondary : ControlAppearance.Transparent;
			}
		}
		Header.Text = PageNames[idx];
		// 创意工坊页面要尽量大：不要页面标题和底部的保存按钮
		bool workshop = idx == 5;
		Header.Visibility = workshop ? Visibility.Collapsed : Visibility.Visible;
		Footer.Visibility = workshop ? Visibility.Collapsed : Visibility.Visible;
		if (workshop)
		{
			WorkshopView wv = EnsureWorkshop();
			wv.Start();
			wv.SyncHost();
		}
		if (idx == 1)
		{
			RefreshBgVideoMonitorOptions();
		}
		if (idx == 3)
		{
			RefreshPreview();
		}
		if (idx == 4 || idx == 0)
		{
			UpdateDevices();
		}
	}

	private void Nav_Click(object sender, RoutedEventArgs e)
	{
		if (sender is FrameworkElement fe && fe.Tag != null)
		{
			SelectPage(int.Parse(fe.Tag.ToString()));
		}
	}

	// ---- appearance ----

	private bool _appearanceReady;

	private bool _watching;

	private bool _pendingWatch;

	private void OnWindowClosing(object sender, System.ComponentModel.CancelEventArgs e)
	{
		if (_readyToClose)
		{
			return;
		}
		if (_closing)
		{
			e.Cancel = true;
			return;
		}
		_closing = true;
		_refresh.Stop();
		if (_workshop == null)
		{
			_readyToClose = true;
			return;
		}
		// 不能在 WM_CLOSE 同步回调里直接让 DestroyWindow 销毁仍挂载的 WebView2 HwndHost，
		// 否则容易与 Chromium COM STA 消息泵死锁导致主窗口无响应。
		// 先退出 WM_CLOSE 栈帧，再短暂等待页面落盘、安全卸载并释放 WebView2，最后真正关闭窗口。
		e.Cancel = true;
		IsEnabled = false;
		WorkshopView wv = _workshop;
		Dispatcher.BeginInvoke((Action)(async () =>
		{
			try
			{
				await wv.FlushBeforeCloseAsync(250);
			}
			catch
			{
			}
			try
			{
				PageWorkshop.Child = null;
				wv.Shutdown();
			}
			catch
			{
			}
			finally
			{
				if (_workshop == wv)
				{
					_workshop = null;
				}
			}
			try
			{
				await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
			}
			catch
			{
			}
			_readyToClose = true;
			try
			{
				Close();
			}
			catch
			{
			}
		}), DispatcherPriority.Normal);
	}

	/// <summary>托盘菜单点击「退出」或自动更新退出前，立即卸载 WebView2 并关闭主窗口。</summary>
	public void ForceShutdownForExit()
	{
		_closing = true;
		_readyToClose = true;
		_refresh.Stop();
		if (_workshop != null)
		{
			try
			{
				PageWorkshop.Child = null;
				_workshop.Shutdown();
			}
			catch
			{
			}
			_workshop = null;
		}
		try
		{
			Close();
		}
		catch
		{
		}
	}

	private void Appearance_Changed(object sender, SelectionChangedEventArgs e)
	{
		if (!_appearanceReady)
		{
			return;
		}
		Config cfg = _engine.Cfg;
		cfg.Theme = ThemeBox.SelectedIndex == 1 ? "light" : (ThemeBox.SelectedIndex == 2 ? "dark" : "system");
		cfg.Backdrop = BackdropBox.SelectedIndex == 1 ? "acrylic" : (BackdropBox.SelectedIndex == 2 ? "none" : "mica");
		ApplyAppearance();
		try
		{
			cfg.Save(_engine.ConfigPath);
		}
		catch
		{
		}
	}

	/// <summary>Theme (system / light / dark) and window background (Mica / Acrylic / none) from the config.</summary>
	private void ApplyAppearance()
	{
		Config cfg = _engine.Cfg;
		WindowBackdropType backdrop = cfg.Backdrop == "acrylic" ? WindowBackdropType.Acrylic : (cfg.Backdrop == "none" ? WindowBackdropType.None : WindowBackdropType.Mica);
		if (_watching)
		{
			try
			{
				SystemThemeWatcher.UnWatch(this);
			}
			catch
			{
			}
			_watching = false;
		}
		_pendingWatch = false;
		if (cfg.Theme == "light" || cfg.Theme == "dark")
		{
			ApplicationThemeManager.Apply(cfg.Theme == "dark" ? ApplicationTheme.Dark : ApplicationTheme.Light, backdrop, updateAccent: true);
		}
		else
		{
			ApplicationThemeManager.ApplySystemTheme(updateAccent: true);
			if (IsLoaded)
			{
				SystemThemeWatcher.Watch(this, backdrop, updateAccents: true);
				_watching = true;
			}
			else
			{
				_pendingWatch = true;
			}
		}
		WindowBackdropType = backdrop;
		UpdateTint();
	}

	/// <summary>Grey layer over the acrylic background (dark grey / light grey by the theme in use).</summary>
	private void UpdateTint()
	{
		Config cfg = _engine.Cfg;
		bool acrylic = cfg.Backdrop == "acrylic";
		bool dark = ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;
		Tint.Fill = new System.Windows.Media.SolidColorBrush(dark ? System.Windows.Media.Color.FromRgb(0x20, 0x20, 0x20) : System.Windows.Media.Color.FromRgb(0xF3, 0xF3, 0xF3));
		Tint.Opacity = acrylic ? cfg.TintPercent / 100.0 : 0.0;
		PageLayer.Background = acrylic ? System.Windows.Media.Brushes.Transparent : (System.Windows.Media.Brush)FindResource("LayerFillColorDefaultBrush");
		TintCard.Visibility = acrylic ? Visibility.Visible : Visibility.Collapsed;
		TintText.Text = cfg.TintPercent + "%";
	}

	private void OnThemeChanged(ApplicationTheme theme, System.Windows.Media.Color accent)
	{
		Dispatcher.BeginInvoke((Action)UpdateTint);
	}

	private void Tint_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (!_appearanceReady)
		{
			return;
		}
		_engine.Cfg.TintPercent = (int)Math.Round(TintSlider.Value);
		UpdateTint();
		_tintSave.Stop();
		_tintSave.Start();
	}

	private readonly DispatcherTimer _tintSave = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

	private bool _bgSyncing;

	private void UpdateBgVideoStatus()
	{
		if (BgVideoStatus != null && _app?.BgVideo != null)
		{
			BgVideoStatus.Text = _app.BgVideo.StatusSummary;
		}
	}

	private void SyncBgVideoControlsFromConfig()
	{
		_bgSyncing = true;
		try
		{
			Config cfg = _engine.Cfg;
			BgVideoEnabled.IsChecked = cfg.BgVideoEnabled;
			PopulateBgVideoMonitorList(cfg.BgVideoMonitor);
			BgVideoSyncMode.SelectedIndex = cfg.BgVideoSyncMode == "desktop_stream" ? 1 : 0;
			BgVideoStreamFpsSlider.Value = Math.Min(60, Math.Max(5, cfg.BgVideoStreamFps));
			BgVideoStreamWidthSlider.Value = Math.Min(2560, Math.Max(640, cfg.BgVideoStreamMaxWidth));
			BgVideoStreamQualitySlider.Value = Math.Min(95, Math.Max(40, cfg.BgVideoStreamQuality));
			BgVideoStreamPanel.Visibility = BgVideoSyncMode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
			BgVideoPort.Value = BgVideoService.ClampPort(cfg.BgVideoPort);
			BgVideoBlurSlider.Value = Math.Min(40, Math.Max(0, cfg.BgVideoBlurPx));
			BgVideoSidebarBlurSlider.Value = Math.Min(40, Math.Max(0, cfg.BgVideoSidebarBlurPx));
			BgVideoCardBlurSlider.Value = Math.Min(40, Math.Max(0, cfg.BgVideoCardBlurPx));
			BgVideoBrightSlider.Value = Math.Min(200, Math.Max(10, Math.Round(cfg.BgVideoBrightness * 100.0)));
			BgVideoCanvasSlider.Value = Math.Min(100, Math.Max(0, Math.Round(cfg.BgVideoCanvasAlpha * 100.0)));
			BgVideoSidebarSlider.Value = Math.Min(100, Math.Max(0, Math.Round(cfg.BgVideoSidebarAlpha * 100.0)));
			BgVideoAuxSlider.Value = Math.Min(100, Math.Max(0, Math.Round(cfg.BgVideoAuxAlpha * 100.0)));
			BgVideoCardSlider.Value = Math.Min(100, Math.Max(0, Math.Round(cfg.BgVideoCardAlpha * 100.0)));
			BgVideoFadeMs.Value = Math.Min(5000, Math.Max(0, cfg.BgVideoFadeMs));
			BgVideoOnUnsupported.SelectedIndex = cfg.BgVideoOnUnsupported == "random_video" ? 1 : (cfg.BgVideoOnUnsupported == "hide" ? 2 : 0);
			BgVideoOnDecodeError.SelectedIndex = cfg.BgVideoOnDecodeError == "random_video" ? 1 : (cfg.BgVideoOnDecodeError == "preview" ? 2 : 0);
			BgVideoPauseHidden.IsChecked = cfg.BgVideoPauseWhenHidden;
			UpdateBgVideoSliderLabels();
		}
		finally
		{
			_bgSyncing = false;
		}
		UpdateBgVideoStatus();
	}

	private void UpdateBgVideoSliderLabels()
	{
		BgVideoStreamFpsText.Text = ((int)Math.Round(BgVideoStreamFpsSlider.Value)) + " fps";
		BgVideoStreamWidthText.Text = ((int)Math.Round(BgVideoStreamWidthSlider.Value)) + " px";
		BgVideoStreamQualityText.Text = ((int)Math.Round(BgVideoStreamQualitySlider.Value)) + "%";
		BgVideoBlurText.Text = BgVideoBlurSlider.Value.ToString("0.#", CultureInfo.InvariantCulture) + " px";
		BgVideoSidebarBlurText.Text = BgVideoSidebarBlurSlider.Value.ToString("0.#", CultureInfo.InvariantCulture) + " px";
		BgVideoCardBlurText.Text = BgVideoCardBlurSlider.Value.ToString("0.#", CultureInfo.InvariantCulture) + " px";
		BgVideoBrightText.Text = ((int)Math.Round(BgVideoBrightSlider.Value)) + "%";
		BgVideoCanvasText.Text = ((int)Math.Round(BgVideoCanvasSlider.Value)) + "%";
		BgVideoSidebarText.Text = ((int)Math.Round(BgVideoSidebarSlider.Value)) + "%";
		BgVideoAuxText.Text = ((int)Math.Round(BgVideoAuxSlider.Value)) + "%";
		BgVideoCardText.Text = ((int)Math.Round(BgVideoCardSlider.Value)) + "%";
	}

	private void PopulateBgVideoMonitorList(string selectedKey)
	{
		if (BgVideoMonitor == null)
		{
			return;
		}
		string normSel = CurrentWallpaper.NormalizeKey(selectedKey);
		List<CurrentWallpaper.MonitorInfo> monitors = CurrentWallpaper.GetConnectedMonitors();
		CurrentWallpaper.MonitorInfo primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();

		BgVideoMonitor.Items.Clear();
		string autoLabel = primary != null
			? ("自动跟随 Windows 主显示器（" + primary.Label + "）")
			: "自动跟随 Windows 主显示器";
		var autoItem = new ComboBoxItem { Content = autoLabel, Tag = "" };
		BgVideoMonitor.Items.Add(autoItem);

		ComboBoxItem toSelect = autoItem;
		foreach (CurrentWallpaper.MonitorInfo m in monitors)
		{
			var item = new ComboBoxItem { Content = m.DisplayLabel, Tag = m.DeviceKey };
			BgVideoMonitor.Items.Add(item);
			if (!string.IsNullOrEmpty(normSel) && string.Equals(CurrentWallpaper.NormalizeKey(m.DeviceKey), normSel, StringComparison.Ordinal))
			{
				toSelect = item;
			}
		}

		if (!string.IsNullOrEmpty(normSel) && normSel != "primary" && normSel != "auto" && toSelect == autoItem)
		{
			string savedLabel = CurrentWallpaper.LabelForKey(selectedKey);
			if (string.IsNullOrEmpty(savedLabel))
			{
				savedLabel = selectedKey;
			}
			var offlineItem = new ComboBoxItem { Content = savedLabel + "（当前未连接，自动回退主屏）", Tag = selectedKey.Trim() };
			BgVideoMonitor.Items.Add(offlineItem);
			toSelect = offlineItem;
		}

		BgVideoMonitor.SelectedItem = toSelect;
	}

	private void RefreshBgVideoMonitorOptions()
	{
		bool prev = _bgSyncing;
		_bgSyncing = true;
		try
		{
			PopulateBgVideoMonitorList(_engine.Cfg.BgVideoMonitor);
		}
		finally
		{
			_bgSyncing = prev;
		}
	}

	private string SelectedBgVideoMonitorKey()
	{
		if (BgVideoMonitor?.SelectedItem is ComboBoxItem item && item.Tag is string key)
		{
			return key.Trim();
		}
		return "";
	}

	private void BgVideoMonitor_Changed(object sender, SelectionChangedEventArgs e)
	{
		if (!_appearanceReady || _bgSyncing)
		{
			return;
		}
		string key = SelectedBgVideoMonitorKey();
		if (string.Equals((_engine.Cfg.BgVideoMonitor ?? "").Trim(), key, StringComparison.OrdinalIgnoreCase))
		{
			return;
		}
		_engine.Cfg.BgVideoMonitor = key;
		try
		{
			_engine.Cfg.Save(_engine.ConfigPath);
		}
		catch
		{
		}
		_app?.BgVideo?.ApplyConfig();
		UpdateBgVideoStatus();
	}

	private void BgVideoMonitorRefresh_Click(object sender, RoutedEventArgs e)
	{
		RefreshBgVideoMonitorOptions();
	}

	private void BgVideoSyncMode_Changed(object sender, SelectionChangedEventArgs e)
	{
		if (BgVideoStreamPanel != null)
		{
			BgVideoStreamPanel.Visibility = BgVideoSyncMode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
		}
	}

	private void BgVideoSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (!_appearanceReady || _bgSyncing)
		{
			return;
		}
		Config cfg = _engine.Cfg;
		cfg.BgVideoStreamFps = Math.Min(60, Math.Max(5, (int)Math.Round(BgVideoStreamFpsSlider.Value)));
		cfg.BgVideoStreamMaxWidth = Math.Min(2560, Math.Max(640, (int)Math.Round(BgVideoStreamWidthSlider.Value)));
		cfg.BgVideoStreamQuality = Math.Min(95, Math.Max(40, (int)Math.Round(BgVideoStreamQualitySlider.Value)));
		cfg.BgVideoBlurPx = Math.Round(BgVideoBlurSlider.Value, 1);
		cfg.BgVideoSidebarBlurPx = Math.Round(BgVideoSidebarBlurSlider.Value, 1);
		cfg.BgVideoCardBlurPx = Math.Round(BgVideoCardBlurSlider.Value, 1);
		cfg.BgVideoBrightness = Math.Round(BgVideoBrightSlider.Value / 100.0, 2);
		cfg.BgVideoCanvasAlpha = Math.Round(BgVideoCanvasSlider.Value / 100.0, 2);
		cfg.BgVideoSidebarAlpha = Math.Round(BgVideoSidebarSlider.Value / 100.0, 2);
		cfg.BgVideoAuxAlpha = Math.Round(BgVideoAuxSlider.Value / 100.0, 2);
		cfg.BgVideoCardAlpha = Math.Round(BgVideoCardSlider.Value / 100.0, 2);
		UpdateBgVideoSliderLabels();
		_app?.BgVideo?.BroadcastSettings();
		_tintSave.Stop();
		_tintSave.Start();
	}

	private void BgVideoRandom_Click(object sender, RoutedEventArgs e)
	{
		ThreadPool.QueueUserWorkItem(delegate
		{
			_app?.BgVideo?.SwitchToRandomVideo();
		});
	}

	// ---- overview ----

	private void UpdateStatus()
	{
		Config cfg = _engine.Cfg;
		SideStatus.Text = cfg.Paused ? "已暂停" : ("运行中 · 每 " + cfg.IntervalMinutes + " 分钟");
		RefreshNow();
		HomeStatus.Text = cfg.Paused ? "已暂停自动切换" : (_app.StatusText.Length > 0 ? _app.StatusText : ("每 " + cfg.IntervalMinutes + " 分钟切换一次"));
		PauseButton.Content = cfg.Paused ? "继续" : "暂停";
		Engine.QueueState q = _engine.ReadQueue();
		HomeRound.Text = q == null ? "还没开始第一轮" : ("始于 " + q.Started.ToString("MM-dd HH:mm") + "，剩余 " + q.Remaining + " / " + q.Length + " 次");
	}

	private void SwitchNow_Click(object sender, RoutedEventArgs e)
	{
		_app.DoSwitch("手动");
		UpdateStatus();
	}

	private void Pause_Click(object sender, RoutedEventArgs e)
	{
		_app.TogglePause();
		UpdateStatus();
	}

	private void ResetRound_Click(object sender, RoutedEventArgs e)
	{
		_engine.ResetQueue();
		_app.ResetTimer();
		UpdateStatus();
		if (_page == 3)
		{
			RefreshPreview();
		}
	}

	private void OpenLog_Click(object sender, RoutedEventArgs e)
	{
		Open(_engine.LogPath);
	}

	private void OpenFolder_Click(object sender, RoutedEventArgs e)
	{
		Open(_engine.Dir);
	}

	private void CheckUpdate_Click(object sender, RoutedEventArgs e)
	{
		_app.CheckUpdatesNow();
	}

	private void UpdateVersion()
	{
		string status = _app.UpdateStatus, latest = _app.AvailableVersion;
		HomeVersion.Text = "当前 v" + Updater.CurrentVersion + (status != null ? "，" + status : latest != null ? "，有新版本 v" + latest : "");
		UpdateButton.Content = latest != null ? "更新到 v" + latest : "检查更新";
		UpdateButton.Appearance = latest != null ? ControlAppearance.Primary : ControlAppearance.Secondary;
		UpdateButton.IsEnabled = status == null;
	}

	private static void Open(string path)
	{
		try
		{
			Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
		}
		catch
		{
		}
	}

	// ---- now playing (thumbnails) ----

	private string _nowSig;

	private bool _nowBusy;

	private sealed class NowEntry
	{
		public CurrentWallpaper.Item Item;

		public System.Windows.Media.Imaging.BitmapSource Image;

		/// <summary>The preview file when it is a GIF (read into memory so the file is not kept open), else null.</summary>
		public byte[] Gif;
	}

	private static byte[] ReadGif(string path)
	{
		try
		{
			return path != null && path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) && new System.IO.FileInfo(path).Length < 32 * 1024 * 1024
				? System.IO.File.ReadAllBytes(path)
				: null;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>Reads WE's current wallpapers on a worker thread; redraws only when they changed.</summary>
	private void RefreshNow(bool force = false)
	{
		if (_nowBusy)
		{
			return;
		}
		_nowBusy = true;
		ThreadPool.QueueUserWorkItem(delegate
		{
			List<NowEntry> entries = null;
			string sig = null;
			try
			{
				_engine.RefreshLiveWallpapers(force);
				List<CurrentWallpaper.Item> items = _engine.CurrentWallpapers();
				sig = string.Join("|", items.Select(i => i.MonitorKey + "=" + i.Folder + "/" + i.Title));
				if (force || sig != _nowSig)
				{
					entries = items.Select(i => new NowEntry { Item = i, Image = LoadThumb(i.PreviewPath, 600), Gif = ReadGif(i.PreviewPath) }).ToList();
				}
			}
			catch
			{
			}
			Dispatcher.BeginInvoke((Action)delegate
			{
				_nowBusy = false;
				if (entries != null)
				{
					_nowSig = sig;
					ShowNow(entries);
				}
			});
		});
	}

	/// <summary>Small decoded copy of a preview image (first frame for GIFs); null when missing or unreadable.</summary>
	internal static System.Windows.Media.Imaging.BitmapSource LoadThumb(string path, int width)
	{
		if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
		{
			return null;
		}
		try
		{
			using var fs = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
			var bi = new System.Windows.Media.Imaging.BitmapImage();
			bi.BeginInit();
			bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
			bi.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile;
			bi.DecodePixelWidth = width;
			bi.StreamSource = fs;
			bi.EndInit();
			bi.Freeze();
			return bi;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// Rounded image (or a placeholder icon). By default it fills its slot (cropped); whole = true shows the whole picture
	/// inside the slot instead (previews are mostly square, the "正在播放" slot is 16:9 and cropping left only a strip).
	/// </summary>
	private static FrameworkElement Thumb(System.Windows.Media.Imaging.BitmapSource img, double width, double height, double radius, byte[] gif = null, bool whole = false)
	{
		var border = new Border
		{
			Width = width,
			Height = height,
			CornerRadius = new CornerRadius(radius),
			Background = (System.Windows.Media.Brush)Application.Current.TryFindResource("ControlFillColorSecondaryBrush")
		};
		if (img == null)
		{
			border.Child = new SymbolIcon { Symbol = SymbolRegular.ImageOff24, FontSize = 28, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
			return border;
		}
		var image = new System.Windows.Controls.Image { Source = img, Stretch = whole ? System.Windows.Media.Stretch.Uniform : System.Windows.Media.Stretch.UniformToFill };
		System.Windows.Media.RenderOptions.SetBitmapScalingMode(image, System.Windows.Media.BitmapScalingMode.HighQuality);
		if (gif != null)
		{
			// animated preview: the first frame (img) shows until the GIF is ready; frames are decoded as they play
			try
			{
				XamlAnimatedGif.AnimationBehavior.SetRepeatBehavior(image, System.Windows.Media.Animation.RepeatBehavior.Forever);
				XamlAnimatedGif.AnimationBehavior.SetSourceStream(image, new System.IO.MemoryStream(gif, writable: false));
			}
			catch
			{
			}
		}
		border.Child = image;
		border.SizeChanged += delegate
		{
			border.Clip = new System.Windows.Media.RectangleGeometry(new Rect(0, 0, border.ActualWidth, border.ActualHeight), radius, radius);
		};
		return border;
	}

	private static void ClearAnimatedGifs(DependencyObject root)
	{
		if (root == null)
		{
			return;
		}
		int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
		for (int i = 0; i < count; i++)
		{
			DependencyObject child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
			if (child is System.Windows.Controls.Image img)
			{
				try
				{
					XamlAnimatedGif.AnimationBehavior.SetSourceStream(img, null);
				}
				catch
				{
				}
			}
			else
			{
				ClearAnimatedGifs(child);
			}
		}
	}

	private void ShowNow(List<NowEntry> entries)
	{
		ClearAnimatedGifs(NowPanel);
		ClearAnimatedGifs(SideThumbs);
		NowPanel.Children.Clear();
		SideThumbs.Children.Clear();
		if (entries.Count == 0)
		{
			HomeCurrent.Text = string.IsNullOrEmpty(_engine.LastTitle) ? "读不到 Wallpaper Engine 的当前壁纸" : ("上次切换：" + _engine.LastTitle);
			SideNow.Visibility = Visibility.Collapsed;
			return;
		}
		HomeCurrent.Text = entries.Count > 1 ? (entries.Count + " 台显示器，包括在 Wallpaper Engine 里手动换的") : "包括在 Wallpaper Engine 里手动换的";
		// one column per monitor, together filling the row; pictures stay 16:9 at whatever width that gives
		NowPanel.Columns = entries.Count;
		NowPanel.Margin = new Thickness(-8, 0, -8, 0);
		for (int i = 0; i < entries.Count; i++)
		{
			NowEntry e = entries[i];
			CurrentWallpaper.Item it = e.Item;
			var card = new StackPanel { Margin = new Thickness(8, 0, 8, 8) };   // same on every card (the grid has -8 on both sides), so all are equally wide
			FrameworkElement thumb = Thumb(e.Image, double.NaN, 169, 6, e.Gif, whole: true);
			// 16:9 slot, at most 360 high (one monitor makes the card as wide as the page)
			card.SizeChanged += (s, a) => thumb.Height = Math.Min(360, Math.Round(a.NewSize.Width * 9 / 16));
			thumb.Cursor = System.Windows.Input.Cursors.Hand;
			thumb.ToolTip = "打开壁纸文件夹";
			string folder = it.Folder;
			thumb.MouseLeftButtonUp += delegate { Open(folder); };
			card.Children.Add(thumb);
			card.Children.Add(new System.Windows.Controls.TextBlock
			{
				Text = it.Title,
				FontWeight = FontWeights.SemiBold,
				TextWrapping = TextWrapping.Wrap,
				MaxHeight = 40,
				TextTrimming = TextTrimming.CharacterEllipsis,
				Margin = new Thickness(2, 8, 0, 0),
				ToolTip = it.Title
			});
			card.Children.Add(new System.Windows.Controls.TextBlock
			{
				Text = it.Monitor + " · " + it.Id,
				Style = (Style)FindResource("Muted"),
				FontSize = 12,
				Margin = new Thickness(2, 2, 0, 6)
			});
			var buttons = new StackPanel { Orientation = Orientation.Horizontal };
			var bFolder = new Wpf.Ui.Controls.Button { Content = "文件夹", Icon = new SymbolIcon { Symbol = SymbolRegular.Folder24 }, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 4, 10, 4) };
			bFolder.Click += delegate { Open(folder); };
			buttons.Children.Add(bFolder);
			if (it.IsWorkshop)
			{
				string id = it.Id;
				var bShop = new Wpf.Ui.Controls.Button { Content = "创意工坊页面", Icon = new SymbolIcon { Symbol = SymbolRegular.Globe24 }, Padding = new Thickness(10, 4, 10, 4) };
				bShop.Click += delegate { ShowWorkshopItem(id); };
				buttons.Children.Add(bShop);
			}
			card.Children.Add(buttons);
			NowPanel.Children.Add(card);

			FrameworkElement small = Thumb(e.Image, double.NaN, entries.Count == 1 ? 110 : 56, 4, e.Gif, whole: true);
			small.Margin = new Thickness(2, 0, 2, 0);
			small.ToolTip = it.Monitor + "：" + it.Title;
			SideThumbs.Children.Add(small);
		}
		SideThumbs.Columns = entries.Count;
		SideTitle.Text = string.Join(" | ", entries.Select(x => x.Item.Title));
		SideTitle.ToolTip = string.Join("\n", entries.Select(x => x.Item.Monitor + "：" + x.Item.Title));
		SideNow.Visibility = Visibility.Visible;
	}

	private void SideNow_Click(object sender, RoutedEventArgs e)
	{
		SelectPage(0);
	}

	// ---- workshop ----

	private WorkshopView EnsureWorkshop()
	{
		if (_workshop == null)
		{
			_workshop = new WorkshopView(_engine);
			_workshop.UnreadChanged += n => Dispatcher.BeginInvoke((Action)delegate
			{
				NavWorkshopBadge.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
				NavWorkshopCount.Text = n > 99 ? "99+" : n.ToString();
			});
			PageWorkshop.Child = _workshop;
		}
		return _workshop;
	}

	// ---- 小窗（查重时对比桌面上的壁纸） ----

	private Rect? _beforeCompact;

	private WindowState _stateBeforeCompact;

	public bool Compact => _beforeCompact != null;

	/// <summary>
	/// 小窗：去掉左边的导航，窗口缩成屏幕右边的一条并且一直在最上面，点「应用」后直接看桌面对比。关掉时回到原来的位置和大小。
	/// </summary>
	public void SetCompact(bool on)
	{
		if (on == Compact)
		{
			return;
		}
		if (on)
		{
			_stateBeforeCompact = WindowState;
			if (WindowState != WindowState.Normal)
			{
				WindowState = WindowState.Normal;
			}
			_beforeCompact = new Rect(Left, Top, Width, Height);
			SideBar.Visibility = Visibility.Collapsed;
			SideCol.Width = new GridLength(0);
			MinWidth = 240;
			Rect work = SystemParameters.WorkArea;
			Width = Math.Min(420, work.Width / 2);
			Height = work.Height - 40;
			Left = work.Right - Width - 20;
			Top = work.Top + 20;
			Topmost = true;
		}
		else
		{
			Rect r = _beforeCompact.Value;
			_beforeCompact = null;
			Topmost = false;
			SideBar.Visibility = Visibility.Visible;
			SideCol.Width = new GridLength(220);
			MinWidth = 860;
			Left = r.Left;
			Top = r.Top;
			Width = r.Width;
			Height = r.Height;
			WindowState = _stateBeforeCompact;
		}
		if (_page == 5)
		{
			_workshop?.SyncHost();
		}
	}

	/// <summary>切到创意工坊页并打开某个壁纸的详情。</summary>
	public void ShowWorkshopItem(string id)
	{
		SelectPage(5);
		_workshop?.ShowItem(id);
	}

	// ---- devices ----

	private void UpdateDevices()
	{
		PortraitState.Text = _app.Portrait.State;
		string fps = _app.Portrait.Fps30State;
		Fps30State.Text = fps.Length > 0 ? fps : "平板同步时自动进行（还没有收到过请求）";
		LanState.Text = "本机地址 " + string.Join("、", LocalAddresses()) + "，端口 " + PortraitService.HttpPort + "（设备自动发现用 " + PortraitService.DiscoveryPort + "）";
		HomeDevices.Text = _app.Portrait.State;
	}

	private static IEnumerable<string> LocalAddresses()
	{
		try
		{
			return Dns.GetHostEntry(Dns.GetHostName()).AddressList
				.Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
				.Select(a => a.ToString()).ToList();
		}
		catch
		{
			return new[] { "?" };
		}
	}

	private void Analyse_Click(object sender, RoutedEventArgs e)
	{
		_app.Portrait.AnalyseNow();
		UpdateDevices();
	}

	// ---- settings ----

	private void BrowseExe_Click(object sender, RoutedEventArgs e)
	{
		var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "wallpaper64.exe|wallpaper64.exe;wallpaper32.exe|所有文件|*.*", Title = "选择 wallpaper64.exe" };
		if (dlg.ShowDialog(this) == true)
		{
			ExePath.Text = dlg.FileName;
		}
	}

	private void BrowseWorkshop_Click(object sender, RoutedEventArgs e)
	{
		using var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = "选择 steamapps\\workshop\\content\\431960 目录" };
		if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
		{
			WorkshopPath.Text = dlg.SelectedPath;
		}
	}

	private void LoadFromConfig()
	{
		Config cfg = _engine.Cfg;
		Interval.Value = Math.Min(1440, Math.Max(1, cfg.IntervalMinutes));
		Startup.IsChecked = TrayApp.IsStartWithWindows();
		ThemeBox.SelectedIndex = cfg.Theme == "light" ? 1 : (cfg.Theme == "dark" ? 2 : 0);
		BackdropBox.SelectedIndex = cfg.Backdrop == "acrylic" ? 1 : (cfg.Backdrop == "none" ? 2 : 0);
		TintSlider.Value = cfg.TintPercent;
		OnlyVisible.IsChecked = cfg.OnlyWhenVisible;
		Idle.Value = Math.Min(600, Math.Max(0, cfg.IdleMinutes));
		SwitchOnStart.IsChecked = cfg.SwitchWhenWEStarts;
		Fullscreen.IsChecked = cfg.PauseWhenFullscreen;
		Mode.SelectedIndex = cfg.Mode == "random" ? 2 : (cfg.Mode == "cycle" ? 1 : 0);
		Rebalance.IsChecked = cfg.RebalanceMidCycle;
		AvoidRecent.Value = Math.Min(100, Math.Max(0, cfg.AvoidRecentCount));
		bool all = string.IsNullOrEmpty(cfg.Monitors) || cfg.Monitors.Trim().ToLowerInvariant() == "all";
		MonAll.IsChecked = all;
		MonList.IsChecked = !all;
		MonText.Text = all ? "0" : cfg.Monitors;
		SameOnAll.IsChecked = cfg.SameOnAllMonitors;
		ExePath.Text = cfg.WallpaperEnginePath ?? "";
		WorkshopPath.Text = cfg.WorkshopPaths.Count > 0 ? cfg.WorkshopPaths[0] : "";
		ExcludeIds.Text = string.Join(", ", cfg.ExcludeIds.ToArray());
		ExcludeWeFolders.IsChecked = cfg.ExcludeWeFolders;
		IncludeLocalProjects.IsChecked = cfg.IncludeLocalProjects;
		LocalProjectsInfo.Text = "Wallpaper Engine 的 projects\\myprojects（自己做的、导入的壁纸），现在有 " + _engine.LocalProjectCount() + " 个；放进文件夹的仍按上一项不播放";
		List<KeyValuePair<string, int>> weFolders = _engine.WeFolders();
		WeFoldersInfo.Text = weFolders.Count == 0
			? "在 Wallpaper Engine 里放进文件夹的壁纸（现在没有文件夹）"
			: "现在的文件夹：" + string.Join("、", weFolders.Select(f => f.Key + "（" + f.Value + " 个）"));
		TScene.IsChecked = cfg.IncludeTypes.Contains("scene");
		TVideo.IsChecked = cfg.IncludeTypes.Contains("video");
		TWeb.IsChecked = cfg.IncludeTypes.Contains("web");
		_tiers.Clear();
		foreach (Tier t in cfg.Tiers.OrderBy(t => t.MaxMonths))
		{
			_tiers.Add(new TierRow { Months = Engine.Fmt(t.MaxMonths), Weight = Engine.Fmt(t.Weight) });
		}
		Older.Value = Math.Min(1000, Math.Max(0, cfg.OlderWeight));
		SyncBgVideoControlsFromConfig();
	}

	private void Save_Click(object sender, RoutedEventArgs e)
	{
		if (SaveAll(resetCycle: false) && _page == 3)
		{
			RefreshPreview();
		}
	}

	private void SaveReset_Click(object sender, RoutedEventArgs e)
	{
		if (SaveAll(resetCycle: true))
		{
			UpdateStatus();
			if (_page == 3)
			{
				RefreshPreview();
			}
		}
	}

	private bool SaveAll(bool resetCycle)
	{
		Config cfg = _engine.Cfg;
		TierGrid.CommitEdit(DataGridEditingUnit.Row, true);
		var tiers = new List<Tier>();
		foreach (TierRow row in _tiers)
		{
			string m = (row.Months ?? "").Trim();
			string w = (row.Weight ?? "").Trim();
			if (m.Length == 0 && w.Length == 0)
			{
				continue;
			}
			if (!double.TryParse(m, NumberStyles.Float, CultureInfo.InvariantCulture, out double months) || months <= 0
				|| !double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out double weight) || weight < 0)
			{
				MessageBox.Show(this, "权重档位里有一行数字不对：月数必须大于 0，次数必须大于等于 0。", "WE 加权轮播", MessageBoxButton.OK, MessageBoxImage.Exclamation);
				SelectPage(2);
				return false;
			}
			tiers.Add(new Tier(months, weight));
		}
		if (tiers.Count == 0)
		{
			MessageBox.Show(this, "至少要有一个档位。", "WE 加权轮播", MessageBoxButton.OK, MessageBoxImage.Exclamation);
			SelectPage(2);
			return false;
		}
		cfg.IntervalMinutes = (int)(Interval.Value ?? cfg.IntervalMinutes);
		cfg.OnlyWhenVisible = OnlyVisible.IsChecked == true;
		cfg.IdleMinutes = (int)(Idle.Value ?? 0);
		cfg.SwitchWhenWEStarts = SwitchOnStart.IsChecked == true;
		cfg.PauseWhenFullscreen = Fullscreen.IsChecked == true;
		cfg.Mode = Mode.SelectedIndex == 2 ? "random" : (Mode.SelectedIndex == 1 ? "cycle" : "grouped");
		cfg.RebalanceMidCycle = Rebalance.IsChecked == true;
		cfg.AvoidRecentCount = (int)(AvoidRecent.Value ?? 0);
		cfg.Monitors = MonAll.IsChecked == true ? "all" : (MonText.Text.Trim().Length > 0 ? MonText.Text.Trim() : "0");
		cfg.SameOnAllMonitors = SameOnAll.IsChecked == true;
		cfg.WallpaperEnginePath = ExePath.Text.Trim();
		cfg.WorkshopPaths = WorkshopPath.Text.Trim().Length > 0 ? new List<string> { WorkshopPath.Text.Trim() } : new List<string>();
		cfg.ExcludeWeFolders = ExcludeWeFolders.IsChecked == true;
		cfg.IncludeLocalProjects = IncludeLocalProjects.IsChecked == true;
		cfg.ExcludeIds = ExcludeIds.Text.Split(new[] { ',', ' ', ';', '，' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
		cfg.IncludeTypes = new List<string>();
		if (TScene.IsChecked == true)
		{
			cfg.IncludeTypes.Add("scene");
		}
		if (TVideo.IsChecked == true)
		{
			cfg.IncludeTypes.Add("video");
		}
		if (TWeb.IsChecked == true)
		{
			cfg.IncludeTypes.Add("web");
		}
		cfg.Tiers = tiers.OrderBy(t => t.MaxMonths).ToList();
		cfg.OlderWeight = Older.Value ?? 0;
		cfg.BgVideoEnabled = BgVideoEnabled.IsChecked == true;
		cfg.BgVideoMonitor = SelectedBgVideoMonitorKey();
		cfg.BgVideoSyncMode = BgVideoSyncMode.SelectedIndex == 1 ? "desktop_stream" : "direct";
		cfg.BgVideoStreamFps = Math.Min(60, Math.Max(5, (int)Math.Round(BgVideoStreamFpsSlider.Value)));
		cfg.BgVideoStreamMaxWidth = Math.Min(2560, Math.Max(640, (int)Math.Round(BgVideoStreamWidthSlider.Value)));
		cfg.BgVideoStreamQuality = Math.Min(95, Math.Max(40, (int)Math.Round(BgVideoStreamQualitySlider.Value)));
		cfg.BgVideoPort = BgVideoService.ClampPort((int)(BgVideoPort.Value ?? cfg.BgVideoPort));
		cfg.BgVideoBlurPx = Math.Round(BgVideoBlurSlider.Value, 1);
		cfg.BgVideoSidebarBlurPx = Math.Round(BgVideoSidebarBlurSlider.Value, 1);
		cfg.BgVideoCardBlurPx = Math.Round(BgVideoCardBlurSlider.Value, 1);
		cfg.BgVideoBrightness = Math.Round(BgVideoBrightSlider.Value / 100.0, 2);
		cfg.BgVideoCanvasAlpha = Math.Round(BgVideoCanvasSlider.Value / 100.0, 2);
		cfg.BgVideoSidebarAlpha = Math.Round(BgVideoSidebarSlider.Value / 100.0, 2);
		cfg.BgVideoAuxAlpha = Math.Round(BgVideoAuxSlider.Value / 100.0, 2);
		cfg.BgVideoCardAlpha = Math.Round(BgVideoCardSlider.Value / 100.0, 2);
		cfg.BgVideoFadeMs = Math.Min(5000, Math.Max(0, (int)(BgVideoFadeMs.Value ?? cfg.BgVideoFadeMs)));
		cfg.BgVideoOnUnsupported = BgVideoOnUnsupported.SelectedIndex == 1 ? "random_video" : (BgVideoOnUnsupported.SelectedIndex == 2 ? "hide" : "keep_last");
		cfg.BgVideoOnDecodeError = BgVideoOnDecodeError.SelectedIndex == 1 ? "random_video" : (BgVideoOnDecodeError.SelectedIndex == 2 ? "preview" : "keep_last");
		cfg.BgVideoPauseWhenHidden = BgVideoPauseHidden.IsChecked == true;
		try
		{
			cfg.Save(_engine.ConfigPath);
		}
		catch (Exception ex)
		{
			MessageBox.Show(this, "保存配置失败：" + ex.Message, "WE 加权轮播", MessageBoxButton.OK, MessageBoxImage.Error);
			return false;
		}
		try
		{
			TrayApp.SetStartWithWindows(Startup.IsChecked == true);
		}
		catch (Exception ex2)
		{
			_engine.Log.Log("设置开机自启失败：" + ex2.Message);
		}
		if (resetCycle)
		{
			_engine.ResetQueue();
			_app.ResetTimer();
		}
		_engine.Log.Log("设置已保存" + (resetCycle ? "，并重新开一轮" : ""));
		_app.OnConfigSaved();
		UpdateStatus();
		SaveStatus.Text = "已保存 " + DateTime.Now.ToString("HH:mm:ss");
		return true;
	}

	// ---- preview ----

	private void RefreshPreview_Click(object sender, RoutedEventArgs e)
	{
		RefreshPreview();
	}

	private void RefreshPreview()
	{
		if (_previewBusy)
		{
			_previewAgain = true;
			return;
		}
		_previewBusy = true;
		if (PreviewGrid.Items.Count == 0)
		{
			Summary.Text = "正在扫描壁纸…";
		}
		ThreadPool.QueueUserWorkItem(delegate
		{
			Engine.Preview p;
			try
			{
				p = _engine.BuildPreview();
			}
			catch (Exception ex)
			{
				p = new Engine.Preview { Error = ex.Message };
			}
			Dispatcher.BeginInvoke((Action)delegate
			{
				_previewBusy = false;
				ShowPreview(p);
				if (_previewAgain)
				{
					_previewAgain = false;
					RefreshPreview();
				}
			});
		});
	}

	private void ShowPreview(Engine.Preview p)
	{
		if (p.Error != null)
		{
			Summary.Text = "无法预览：" + p.Error;
			PreviewGrid.ItemsSource = null;
			return;
		}
		Engine.QueueState queue = p.Queue;
		string[] tiers = (from w in p.All
			group w by w.Tier into g
			orderby g.Min(w => w.AgeDays)
			select g.Key + " " + g.Count() + "张×" + Engine.Fmt(g.First().Weight)).ToArray();
		string text = "共 " + p.All.Count + " 张壁纸　" + string.Join("　", tiers) + "\r\n";
		if (_engine.Cfg.Mode == "random")
		{
			text += "纯加权随机模式：次数为相对概率。";
		}
		else
		{
			text += "一轮 = " + p.CycleLength + " 次切换，按每 " + _engine.Cfg.IntervalMinutes + " 分钟、每天用电脑 8 小时估算约 " + p.EstimatedDays.ToString("0.0") + " 天。";
			if (queue != null)
			{
				text += "　当前轮：始于 " + queue.Started.ToString("MM-dd HH:mm") + "，剩余 " + queue.Remaining + "/" + queue.Length + "。";
				if (queue.Groups != null && queue.CurrentGroup >= 0)
				{
					var groups = new List<string>();
					for (int i = 0; i < queue.Groups.Count; i++)
					{
						groups.Add(_engine.GroupName(i) + " 剩 " + queue.Groups[i].Count);
					}
					text += "\r\n正在放第 " + (queue.CurrentGroup + 1) + " 组（" + _engine.GroupName(queue.CurrentGroup) + "）；各组：" + string.Join("，", groups.ToArray());
				}
			}
			else
			{
				text += "　还没开始第一轮。";
			}
		}
		text += "\r\nWallpaper Engine：" + p.Paths.Exe + "　创意工坊：" + string.Join("; ", p.Paths.Workshop.ToArray());
		if (!string.IsNullOrEmpty(p.Paths.Local))
		{
			text += "　本地项目：" + p.Paths.Local;
		}
		Summary.Text = text;
		var rows = new List<PreviewRow>(p.All.Count);
		foreach (Wallpaper w in p.All)
		{
			string played = "";
			if (queue != null && queue.Members.Contains(w.Id))
			{
				int done = queue.Played.ContainsKey(w.Id) ? queue.Played[w.Id] : 0;
				int left = queue.Groups == null ? queue.Queue.Count(x => x == w.Id) : queue.Groups.Sum(g => g.Count(x => x == w.Id));
				played = done + " / " + left;
			}
			rows.Add(new PreviewRow
			{
				Id = w.Id,
				Title = w.Title,
				Type = w.Type,
				Added = w.Added.ToString("yyyy-MM-dd"),
				Days = Engine.Fmt(w.AgeDays),
				Tier = w.Tier,
				Weight = Engine.Fmt(w.Weight),
				Played = played
			});
		}
		PreviewGrid.ItemsSource = rows;
	}
}
