using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace WERandom;

/// <summary>
/// Captures Wallpaper Engine's live render window (child of WorkerW / Progman) using
/// PrintWindow(PW_RENDERFULLCONTENT), so foreground windows and desktop icons are excluded.
/// Reuses Bitmap / MemoryStream buffers per capture session to avoid GC stalls.
/// </summary>
internal static class DesktopWallpaperCapture
{
	private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

	[StructLayout(LayoutKind.Sequential)]
	private struct RECT
	{
		public int Left;
		public int Top;
		public int Right;
		public int Bottom;
	}

	[DllImport("user32.dll")]
	private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

	[DllImport("user32.dll")]
	private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int maxCount);

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

	[DllImport("user32.dll")]
	private static extern bool IsWindow(IntPtr hWnd);

	[DllImport("user32.dll")]
	private static extern bool IsWindowVisible(IntPtr hWnd);

	[DllImport("user32.dll")]
	private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

	private const uint PwRenderFullContent = 2;

	private static readonly ImageCodecInfo JpegCodec = ImageCodecInfo.GetImageEncoders()
		.FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

	/// <summary>Reusable per-connection buffer set to avoid multi-GB/s Bitmap allocations.</summary>
	public sealed class Session : IDisposable
	{
		private Bitmap _raw;
		private Bitmap _scaled;
		private readonly MemoryStream _ms = new MemoryStream(131072);
		private int _frameIndex;

		public byte[] CaptureJpeg(IntPtr hWnd, int maxWidth, int quality, out bool looksBlack)
		{
			looksBlack = false;
			if (!IsValidWindow(hWnd) || !GetWindowRect(hWnd, out RECT r))
			{
				return null;
			}
			int srcW = r.Right - r.Left;
			int srcH = r.Bottom - r.Top;
			if (srcW < 64 || srcH < 64)
			{
				return null;
			}

			if (_raw == null || _raw.Width != srcW || _raw.Height != srcH)
			{
				_raw?.Dispose();
				_raw = new Bitmap(srcW, srcH, PixelFormat.Format32bppRgb);
			}

			bool ok;
			using (Graphics g = Graphics.FromImage(_raw))
			{
				IntPtr hdc = g.GetHdc();
				try
				{
					ok = PrintWindow(hWnd, hdc, PwRenderFullContent);
				}
				finally
				{
					g.ReleaseHdc(hdc);
				}
			}
			if (!ok)
			{
				return null;
			}

			// Check for black frames occasionally (avoids 9x LockBits overhead on every frame)
			if ((_frameIndex++ % 20) == 0)
			{
				looksBlack = SampleIsAllBlack(_raw);
			}

			Bitmap toEncode = _raw;
			int targetMax = Math.Max(640, Math.Min(3840, maxWidth));
			if (srcW > targetMax)
			{
				int dstW = targetMax;
				int dstH = Math.Max(1, (int)Math.Round((double)srcH * dstW / srcW));
				if (_scaled == null || _scaled.Width != dstW || _scaled.Height != dstH)
				{
					_scaled?.Dispose();
					_scaled = new Bitmap(dstW, dstH, PixelFormat.Format24bppRgb);
				}
				using (Graphics sg = Graphics.FromImage(_scaled))
				{
					sg.CompositingMode = CompositingMode.SourceCopy;
					sg.CompositingQuality = CompositingQuality.HighSpeed;
					sg.InterpolationMode = InterpolationMode.Low;
					sg.SmoothingMode = SmoothingMode.None;
					sg.PixelOffsetMode = PixelOffsetMode.Half;
					sg.DrawImage(_raw, 0, 0, dstW, dstH);
				}
				toEncode = _scaled;
			}

			_ms.SetLength(0);
			if (JpegCodec != null)
			{
				using var ep = new EncoderParameters(1);
				ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, Math.Max(40L, Math.Min(95L, quality)));
				toEncode.Save(_ms, JpegCodec, ep);
			}
			else
			{
				toEncode.Save(_ms, ImageFormat.Jpeg);
			}
			return _ms.ToArray();
		}

		public void Dispose()
		{
			_raw?.Dispose();
			_raw = null;
			_scaled?.Dispose();
			_scaled = null;
			_ms.Dispose();
		}
	}

	/// <summary>Locates the Wallpaper Engine render window matching the target monitor bounds (or primary monitor by default).</summary>
	public static IntPtr FindRenderWindow(Rectangle? targetBounds = null)
	{
		var wePids = new HashSet<uint>();
		try
		{
			foreach (Process p in Process.GetProcessesByName("wallpaper64"))
			{
				wePids.Add((uint)p.Id);
				p.Dispose();
			}
			foreach (Process p in Process.GetProcessesByName("wallpaper32"))
			{
				wePids.Add((uint)p.Id);
				p.Dispose();
			}
		}
		catch
		{
		}
		if (wePids.Count == 0)
		{
			return IntPtr.Zero;
		}

		bool hasTarget = targetBounds.HasValue && targetBounds.Value.Width > 0 && targetBounds.Value.Height > 0;
		Rectangle target = hasTarget ? targetBounds.Value : Rectangle.Empty;

		IntPtr bestDesktopChild = IntPtr.Zero;
		double bestDesktopScore = -1;
		IntPtr bestAny = IntPtr.Zero;
		double bestAnyScore = -1;

		double ScoreWindow(RECT r)
		{
			int w = r.Right - r.Left;
			int ht = r.Bottom - r.Top;
			long area = (long)w * ht;
			if (hasTarget)
			{
				var wr = new Rectangle(r.Left, r.Top, w, ht);
				Rectangle inter = Rectangle.Intersect(wr, target);
				long interArea = inter.IsEmpty ? 0 : (long)inter.Width * inter.Height;
				if (interArea > 0)
				{
					long targetArea = (long)target.Width * target.Height;
					long unionArea = Math.Max(1, area + targetArea - interArea);
					double iou = (double)interArea / unionArea;
					return 1000.0 + iou * 1000.0;
				}
				// No overlap with target monitor: strongly penalize, prefer primary as fallback
				bool isPrim = Math.Abs(r.Left) < 64 && Math.Abs(r.Top) < 64;
				return (isPrim ? 100.0 : 0.0) + Math.Min(99.0, area / 1_000_000.0);
			}
			// No explicit targetBounds: strictly prefer Windows primary monitor (origin ~ 0,0) over larger secondary screens
			bool primaryBonus = Math.Abs(r.Left) < 64 && Math.Abs(r.Top) < 64;
			return (primaryBonus ? 1000.0 : 0.0) + Math.Min(999.0, area / 100_000.0);
		}

		void Inspect(IntPtr h, bool underDesktopHost)
		{
			if (!IsWindowVisible(h))
			{
				return;
			}
			GetWindowThreadProcessId(h, out uint pid);
			if (!wePids.Contains(pid))
			{
				return;
			}
			if (!GetWindowRect(h, out RECT r))
			{
				return;
			}
			int w = r.Right - r.Left;
			int ht = r.Bottom - r.Top;
			if (w < 640 || ht < 360)
			{
				return;
			}
			double score = ScoreWindow(r);
			if (underDesktopHost)
			{
				if (score > bestDesktopScore)
				{
					bestDesktopScore = score;
					bestDesktopChild = h;
				}
			}
			else if (score > bestAnyScore)
			{
				bestAnyScore = score;
				bestAny = h;
			}
		}

		var sb = new StringBuilder(64);
		EnumWindows((h, _) =>
		{
			sb.Clear();
			GetClassName(h, sb, sb.Capacity);
			string cls = sb.ToString();
			bool isDesktopHost = cls == "WorkerW" || cls == "Progman";
			Inspect(h, underDesktopHost: false);
			EnumChildWindows(h, (ch, __) =>
			{
				Inspect(ch, underDesktopHost: isDesktopHost);
				return true;
			}, IntPtr.Zero);
			return true;
		}, IntPtr.Zero);

		return bestDesktopChild != IntPtr.Zero ? bestDesktopChild : bestAny;
	}

	public static bool IsValidWindow(IntPtr hWnd)
	{
		return hWnd != IntPtr.Zero && IsWindow(hWnd) && IsWindowVisible(hWnd);
	}

	private static bool SampleIsAllBlack(Bitmap bmp)
	{
		int w = bmp.Width;
		int h = bmp.Height;
		int[] xs = { w / 5, w / 2, w * 4 / 5 };
		int[] ys = { h / 5, h / 2, h * 4 / 5 };
		foreach (int y in ys)
		{
			foreach (int x in xs)
			{
				Color c = bmp.GetPixel(x, y);
				if (c.R > 4 || c.G > 4 || c.B > 4)
				{
					return false;
				}
			}
		}
		return true;
	}
}
