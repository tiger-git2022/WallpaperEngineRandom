using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace WERandom;

/// <summary>
/// High-FPS GPU capture session using Windows Graphics Capture (CreateForWindow) +
/// Direct3D 11 fullscreen-triangle shader downscale + small staging readback -> JPEG.
/// Avoids 4K GDI PrintWindow readback bottleneck (~55ms -> ~4ms per frame).
/// </summary>
internal sealed class WgcD3D11Capture : IDisposable
{
	private static readonly Guid IidDxgiDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
	private static readonly Guid IidTexture2D = new Guid("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
	private static readonly Guid IidGraphicsCaptureItemInterop = new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
	private static readonly Guid IidGraphicsCaptureItem = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
	private static readonly Guid IidFramePoolStatics2 = new Guid("589B103F-6BBC-5DF5-A991-02E28B3B66D5");
	private static readonly Guid IidCaptureSession2 = new Guid("2C39AE40-7D2E-5044-804E-8B6799D4CF9E");
	private static readonly Guid IidCaptureSession3 = new Guid("F2CDD966-22AE-5EA1-9596-3A289344C3BE");
	private static readonly Guid IidDxgiInterfaceAccess = new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
	private static readonly Guid IidClosable = new Guid("30D5A829-7FA4-4026-83BB-D75BAE4EA99E");

	private const int Bgra8Format = 87;
	private const uint GaRoot = 2;

	private const string BlitHlsl = @"
Texture2D tex : register(t0);
SamplerState smp : register(s0);
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
VSOut VS(uint id : SV_VertexID) {
  VSOut o;
  float2 uv = float2((id << 1) & 2, id & 2);
  o.uv = uv;
  o.pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
  return o;
}
float4 PS(VSOut i) : SV_Target { return tex.Sample(smp, i.uv); }
";

	[DllImport("d3d11.dll")]
	private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr sw, uint flags, IntPtr featureLevels, uint flCount, uint sdkVer, out IntPtr device, out int featureLevel, out IntPtr context);

	[DllImport("d3d11.dll")]
	private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

	[DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
	private static extern int D3DCompile(string src, IntPtr srcLen, string name, IntPtr defines, IntPtr include, string entry, string target, uint f1, uint f2, out IntPtr code, out IntPtr err);

	[DllImport("combase.dll")]
	private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string src, int len, out IntPtr hstring);

	[DllImport("combase.dll")]
	private static extern int WindowsDeleteString(IntPtr hstring);

	[DllImport("combase.dll")]
	private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

	[DllImport("user32.dll")]
	private static extern IntPtr GetParent(IntPtr hWnd);

	[DllImport("user32.dll")]
	private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

	[StructLayout(LayoutKind.Sequential)]
	private struct RECT { public int Left, Top, Right, Bottom; }

	[StructLayout(LayoutKind.Sequential)]
	private struct SizeInt32 { public int Width, Height; }

	[StructLayout(LayoutKind.Sequential)]
	private struct D3D11_TEXTURE2D_DESC
	{
		public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct D3D11_SAMPLER_DESC
	{
		public uint Filter, AddressU, AddressV, AddressW;
		public float MipLODBias;
		public uint MaxAnisotropy, ComparisonFunc;
		public float BorderR, BorderG, BorderB, BorderA, MinLOD, MaxLOD;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct D3D11_VIEWPORT
	{
		public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct D3D11_MAPPED_SUBRESOURCE
	{
		public IntPtr pData;
		public uint RowPitch, DepthPitch;
	}

	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr GetBufferPointerDelegate(IntPtr blob);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr GetBufferSizeDelegate(IntPtr blob);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateForWindowDelegate(IntPtr interop, IntPtr hwnd, ref Guid riid, out IntPtr item);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetSizeDelegate(IntPtr item, out SizeInt32 size);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateFreeThreadedDelegate(IntPtr statics, IntPtr device, int pixelFormat, int numBuffers, SizeInt32 size, out IntPtr pool);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int RecreatePoolDelegate(IntPtr pool, IntPtr device, int pixelFormat, int numBuffers, SizeInt32 size);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int TryGetNextFrameDelegate(IntPtr pool, out IntPtr frame);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateCaptureSessionDelegate(IntPtr pool, IntPtr item, out IntPtr session);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int StartCaptureDelegate(IntPtr session);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PutBoolDelegate(IntPtr obj, byte val);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CloseDelegate(IntPtr closable);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetSurfaceDelegate(IntPtr frame, out IntPtr surface);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetContentSizeDelegate(IntPtr frame, out SizeInt32 size);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetInterfaceDelegate(IntPtr access, ref Guid iid, out IntPtr res);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetTexDescDelegate(IntPtr tex, out D3D11_TEXTURE2D_DESC desc);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTexture2DDelegate(IntPtr dev, ref D3D11_TEXTURE2D_DESC desc, IntPtr init, out IntPtr tex);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateSRVDelegate(IntPtr dev, IntPtr res, IntPtr desc, out IntPtr srv);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateRTVDelegate(IntPtr dev, IntPtr res, IntPtr desc, out IntPtr rtv);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateVSDelegate(IntPtr dev, IntPtr bc, IntPtr len, IntPtr cls, out IntPtr vs);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreatePSDelegate(IntPtr dev, IntPtr bc, IntPtr len, IntPtr cls, out IntPtr ps);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateSamplerDelegate(IntPtr dev, ref D3D11_SAMPLER_DESC desc, out IntPtr smp);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void PSSetSRVDelegate(IntPtr ctx, uint slot, uint num, ref IntPtr srv);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void PSSetShaderDelegate(IntPtr ctx, IntPtr ps, IntPtr cls, uint num);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void PSSetSamplersDelegate(IntPtr ctx, uint slot, uint num, ref IntPtr smp);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void VSSetShaderDelegate(IntPtr ctx, IntPtr vs, IntPtr cls, uint num);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DrawDelegate(IntPtr ctx, uint vcount, uint start);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void IASetTopologyDelegate(IntPtr ctx, uint topo);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void OMSetRTVDelegate(IntPtr ctx, uint num, ref IntPtr rtv, IntPtr dsv);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void RSSetViewportsDelegate(IntPtr ctx, uint num, ref D3D11_VIEWPORT vp);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResourceDelegate(IntPtr ctx, IntPtr dst, IntPtr src);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MapDelegate(IntPtr ctx, IntPtr res, uint sub, uint mapType, uint flags, out D3D11_MAPPED_SUBRESOURCE mapped);
	[UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UnmapDelegate(IntPtr ctx, IntPtr res, uint sub);

	private static readonly ImageCodecInfo JpegCodec = ImageCodecInfo.GetImageEncoders()
		.FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

	private IntPtr _dev;
	private IntPtr _ctx;
	private IntPtr _dxgiDev;
	private IntPtr _winrtDev;
	private IntPtr _item;
	private IntPtr _pool;
	private IntPtr _session;
	private IntPtr _vs;
	private IntPtr _ps;
	private IntPtr _smp;

	private IntPtr _srvCopyTex;
	private int _srvCopyW;
	private int _srvCopyH;

	private IntPtr _dstTex;
	private IntPtr _rtv;
	private IntPtr _stgTex;
	private int _dstW;
	private int _dstH;

	private SizeInt32 _poolSize;
	private int _frameCounter;
	private readonly MemoryStream _ms = new MemoryStream(131072);
	private EncoderParameters _encParams;
	private int _cachedQuality = -1;

	private TryGetNextFrameDelegate _tryGetNextFrame;
	private RecreatePoolDelegate _recreatePool;
	private CreateTexture2DDelegate _createTex;
	private CreateSRVDelegate _createSRV;
	private CreateRTVDelegate _createRTV;
	private PSSetSRVDelegate _psSetSRV;
	private PSSetShaderDelegate _psSetShader;
	private PSSetSamplersDelegate _psSetSamplers;
	private VSSetShaderDelegate _vsSetShader;
	private DrawDelegate _draw;
	private IASetTopologyDelegate _iaSetTopo;
	private OMSetRTVDelegate _omSetRTV;
	private RSSetViewportsDelegate _rsSetVP;
	private CopyResourceDelegate _copyRes;
	private MapDelegate _map;
	private UnmapDelegate _unmap;

	public IntPtr CapturedHwnd { get; private set; }

	public static bool TryCreate(IntPtr wpHwnd, out WgcD3D11Capture capture, out string error)
	{
		capture = null;
		error = "";
		if (wpHwnd == IntPtr.Zero)
		{
			error = "目标窗口为空";
			return false;
		}

		// WGC CreateForWindow requires a top-level HWND; try wpHwnd directly, then parent, then GA_ROOT (WorkerW/Progman).
		IntPtr[] candidates = BuildCandidates(wpHwnd);
		foreach (IntPtr h in candidates)
		{
			var c = new WgcD3D11Capture();
			if (c.Initialize(h, out string err))
			{
				capture = c;
				return true;
			}
			c.Dispose();
			error = err;
		}
		return false;
	}

	private static IntPtr[] BuildCandidates(IntPtr wpHwnd)
	{
		var list = new System.Collections.Generic.List<IntPtr>();
		void Add(IntPtr h)
		{
			if (h != IntPtr.Zero && !list.Contains(h))
			{
				list.Add(h);
			}
		}
		Add(wpHwnd);
		Add(GetParent(wpHwnd));
		Add(GetAncestor(wpHwnd, GaRoot));
		return list.ToArray();
	}

	private bool Initialize(IntPtr targetHwnd, out string error)
	{
		error = "";
		try
		{
			int hr = D3D11CreateDevice(IntPtr.Zero, 1 /*HW*/, IntPtr.Zero, 0x20 /*BGRA*/, IntPtr.Zero, 0, 7, out _dev, out _, out _ctx);
			if (hr != 0 || _dev == IntPtr.Zero || _ctx == IntPtr.Zero)
			{
				error = "D3D11CreateDevice 失败: 0x" + hr.ToString("X");
				return false;
			}

			Guid iidDxgi = IidDxgiDevice;
			hr = Marshal.QueryInterface(_dev, ref iidDxgi, out _dxgiDev);
			if (hr != 0 || _dxgiDev == IntPtr.Zero)
			{
				error = "QueryInterface IDXGIDevice 失败: 0x" + hr.ToString("X");
				return false;
			}

			hr = CreateDirect3D11DeviceFromDXGIDevice(_dxgiDev, out _winrtDev);
			if (hr != 0 || _winrtDev == IntPtr.Zero)
			{
				error = "CreateDirect3D11DeviceFromDXGIDevice 失败: 0x" + hr.ToString("X");
				return false;
			}

			if (!InitShaders(out error))
			{
				return false;
			}

			IntPtr interop = GetActivationFactory("Windows.Graphics.Capture.GraphicsCaptureItem", IidGraphicsCaptureItemInterop, out hr);
			if (interop == IntPtr.Zero)
			{
				error = "获取 IGraphicsCaptureItemInterop 失败: 0x" + hr.ToString("X");
				return false;
			}
			try
			{
				Guid iidItem = IidGraphicsCaptureItem;
				hr = Vtbl<CreateForWindowDelegate>(interop, 3)(interop, targetHwnd, ref iidItem, out _item);
				if (hr != 0 || _item == IntPtr.Zero)
				{
					error = "CreateForWindow(0x" + targetHwnd.ToString("X") + ") 失败: 0x" + hr.ToString("X");
					return false;
				}
			}
			finally
			{
				Marshal.Release(interop);
			}

			Vtbl<GetSizeDelegate>(_item, 7)(_item, out SizeInt32 sz);
			if (sz.Width <= 0 || sz.Height <= 0)
			{
				if (GetWindowRect(targetHwnd, out RECT r) && (r.Right - r.Left) > 0 && (r.Bottom - r.Top) > 0)
				{
					sz.Width = r.Right - r.Left;
					sz.Height = r.Bottom - r.Top;
				}
				else
				{
					error = "WGC 窗口尺寸无效 (0x0)";
					return false;
				}
			}
			_poolSize = sz;

			IntPtr poolStatics = GetActivationFactory("Windows.Graphics.Capture.Direct3D11CaptureFramePool", IidFramePoolStatics2, out hr);
			if (poolStatics == IntPtr.Zero)
			{
				error = "获取 FramePoolStatics2 失败: 0x" + hr.ToString("X");
				return false;
			}
			try
			{
				hr = Vtbl<CreateFreeThreadedDelegate>(poolStatics, 6)(poolStatics, _winrtDev, Bgra8Format, 2, sz, out _pool);
				if (hr != 0 || _pool == IntPtr.Zero)
				{
					error = "CreateFreeThreaded 失败: 0x" + hr.ToString("X");
					return false;
				}
			}
			finally
			{
				Marshal.Release(poolStatics);
			}

			hr = Vtbl<CreateCaptureSessionDelegate>(_pool, 10)(_pool, _item, out _session);
			if (hr != 0 || _session == IntPtr.Zero)
			{
				error = "CreateCaptureSession 失败: 0x" + hr.ToString("X");
				return false;
			}

			// Disable cursor and yellow capture border when supported (Windows 10 2004+ / Windows 11)
			Guid iidS2 = IidCaptureSession2;
			if (Marshal.QueryInterface(_session, ref iidS2, out IntPtr s2) == 0 && s2 != IntPtr.Zero)
			{
				try { Vtbl<PutBoolDelegate>(s2, 7)(s2, 0); } catch { }
				Marshal.Release(s2);
			}
			Guid iidS3 = IidCaptureSession3;
			if (Marshal.QueryInterface(_session, ref iidS3, out IntPtr s3) == 0 && s3 != IntPtr.Zero)
			{
				try { Vtbl<PutBoolDelegate>(s3, 7)(s3, 0); } catch { }
				Marshal.Release(s3);
			}

			hr = Vtbl<StartCaptureDelegate>(_session, 6)(_session);
			if (hr != 0)
			{
				error = "StartCapture 失败: 0x" + hr.ToString("X");
				return false;
			}

			_recreatePool = Vtbl<RecreatePoolDelegate>(_pool, 6);
			_tryGetNextFrame = Vtbl<TryGetNextFrameDelegate>(_pool, 7);
			CapturedHwnd = targetHwnd;
			return true;
		}
		catch (Exception ex)
		{
			error = ex.Message;
			return false;
		}
	}

	private bool InitShaders(out string error)
	{
		error = "";
		_createTex = Vtbl<CreateTexture2DDelegate>(_dev, 5);
		_createSRV = Vtbl<CreateSRVDelegate>(_dev, 7);
		_createRTV = Vtbl<CreateRTVDelegate>(_dev, 9);
		var createVS = Vtbl<CreateVSDelegate>(_dev, 12);
		var createPS = Vtbl<CreatePSDelegate>(_dev, 15);
		var createSmp = Vtbl<CreateSamplerDelegate>(_dev, 23);

		_psSetSRV = Vtbl<PSSetSRVDelegate>(_ctx, 8);
		_psSetShader = Vtbl<PSSetShaderDelegate>(_ctx, 9);
		_psSetSamplers = Vtbl<PSSetSamplersDelegate>(_ctx, 10);
		_vsSetShader = Vtbl<VSSetShaderDelegate>(_ctx, 11);
		_draw = Vtbl<DrawDelegate>(_ctx, 13);
		_map = Vtbl<MapDelegate>(_ctx, 14);
		_unmap = Vtbl<UnmapDelegate>(_ctx, 15);
		_iaSetTopo = Vtbl<IASetTopologyDelegate>(_ctx, 24);
		_omSetRTV = Vtbl<OMSetRTVDelegate>(_ctx, 33);
		_rsSetVP = Vtbl<RSSetViewportsDelegate>(_ctx, 44);
		_copyRes = Vtbl<CopyResourceDelegate>(_ctx, 47);

		IntPtr vsBlob = IntPtr.Zero;
		IntPtr psBlob = IntPtr.Zero;
		IntPtr errBlob = IntPtr.Zero;
		try
		{
			int hr = D3DCompile(BlitHlsl, (IntPtr)BlitHlsl.Length, "blit", IntPtr.Zero, IntPtr.Zero, "VS", "vs_4_0", 0, 0, out vsBlob, out errBlob);
			SafeRelease(ref errBlob);
			if (hr != 0 || vsBlob == IntPtr.Zero)
			{
				error = "编译 VS 失败: 0x" + hr.ToString("X");
				return false;
			}
			hr = D3DCompile(BlitHlsl, (IntPtr)BlitHlsl.Length, "blit", IntPtr.Zero, IntPtr.Zero, "PS", "ps_4_0", 0, 0, out psBlob, out errBlob);
			SafeRelease(ref errBlob);
			if (hr != 0 || psBlob == IntPtr.Zero)
			{
				error = "编译 PS 失败: 0x" + hr.ToString("X");
				return false;
			}

			var getPtr = Vtbl<GetBufferPointerDelegate>(vsBlob, 3);
			var getSz = Vtbl<GetBufferSizeDelegate>(vsBlob, 4);
			hr = createVS(_dev, getPtr(vsBlob), getSz(vsBlob), IntPtr.Zero, out _vs);
			if (hr != 0)
			{
				error = "CreateVertexShader 失败: 0x" + hr.ToString("X");
				return false;
			}
			hr = createPS(_dev, getPtr(psBlob), getSz(psBlob), IntPtr.Zero, out _ps);
			if (hr != 0)
			{
				error = "CreatePixelShader 失败: 0x" + hr.ToString("X");
				return false;
			}

			var smpDesc = new D3D11_SAMPLER_DESC
			{
				Filter = 21, // MIN_MAG_MIP_LINEAR
				AddressU = 3, // CLAMP
				AddressV = 3,
				AddressW = 3,
				MaxLOD = float.MaxValue
			};
			hr = createSmp(_dev, ref smpDesc, out _smp);
			if (hr != 0)
			{
				error = "CreateSamplerState 失败: 0x" + hr.ToString("X");
				return false;
			}
			return true;
		}
		finally
		{
			SafeRelease(ref vsBlob);
			SafeRelease(ref psBlob);
			SafeRelease(ref errBlob);
		}
	}

	/// <summary>
	/// Pulls the latest available WGC frame (draining stale queued frames), downscales on GPU,
	/// and encodes JPEG into the internal reusable buffer (zero-copy out segment).
	/// Returns false when no new frame has arrived yet.
	/// </summary>
	public bool TryCaptureNextJpeg(int maxWidth, int quality, out byte[] buffer, out int length, out bool looksBlack)
	{
		buffer = null;
		length = 0;
		looksBlack = false;
		IntPtr latest = IntPtr.Zero;
		while (true)
		{
			int hr = _tryGetNextFrame(_pool, out IntPtr next);
			if (hr != 0 || next == IntPtr.Zero)
			{
				break;
			}
			if (latest != IntPtr.Zero)
			{
				CloseAndRelease(ref latest);
			}
			latest = next;
		}
		if (latest == IntPtr.Zero)
		{
			return false;
		}

		IntPtr surface = IntPtr.Zero;
		IntPtr access = IntPtr.Zero;
		IntPtr tex = IntPtr.Zero;
		IntPtr srv = IntPtr.Zero;
		try
		{
			Vtbl<GetContentSizeDelegate>(latest, 8)(latest, out SizeInt32 contentSize);
			if (contentSize.Width > 0 && contentSize.Height > 0
				&& (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height))
			{
				_poolSize = contentSize;
				_recreatePool(_pool, _winrtDev, Bgra8Format, 2, contentSize);
			}

			int hr = Vtbl<GetSurfaceDelegate>(latest, 6)(latest, out surface);
			if (hr != 0 || surface == IntPtr.Zero)
			{
				return false;
			}
			Guid iidAccess = IidDxgiInterfaceAccess;
			hr = Marshal.QueryInterface(surface, ref iidAccess, out access);
			if (hr != 0 || access == IntPtr.Zero)
			{
				return false;
			}
			Guid iidTex = IidTexture2D;
			hr = Vtbl<GetInterfaceDelegate>(access, 3)(access, ref iidTex, out tex);
			if (hr != 0 || tex == IntPtr.Zero)
			{
				return false;
			}

			Vtbl<GetTexDescDelegate>(tex, 10)(tex, out D3D11_TEXTURE2D_DESC td);
			int srcW = (int)td.Width;
			int srcH = (int)td.Height;
			if (srcW < 64 || srcH < 64)
			{
				return false;
			}

			int targetMax = Math.Max(640, Math.Min(3840, maxWidth));
			int dstW = srcW > targetMax ? targetMax : srcW;
			int dstH = srcW > targetMax ? Math.Max(1, (int)Math.Round((double)srcH * dstW / srcW)) : srcH;
			EnsureTargets(dstW, dstH);

			IntPtr sampleSource = tex;
			if ((td.BindFlags & 0x8) == 0)
			{
				EnsureSrvCopy(srcW, srcH);
				_copyRes(_ctx, _srvCopyTex, tex);
				sampleSource = _srvCopyTex;
			}

			hr = _createSRV(_dev, sampleSource, IntPtr.Zero, out srv);
			if (hr != 0 || srv == IntPtr.Zero)
			{
				return false;
			}

			var vp = new D3D11_VIEWPORT { TopLeftX = 0, TopLeftY = 0, Width = dstW, Height = dstH, MinDepth = 0, MaxDepth = 1 };
			_iaSetTopo(_ctx, 4 /*TRIANGLELIST*/);
			_vsSetShader(_ctx, _vs, IntPtr.Zero, 0);
			_psSetShader(_ctx, _ps, IntPtr.Zero, 0);
			_psSetSamplers(_ctx, 0, 1, ref _smp);
			_omSetRTV(_ctx, 1, ref _rtv, IntPtr.Zero);
			_rsSetVP(_ctx, 1, ref vp);
			_psSetSRV(_ctx, 0, 1, ref srv);
			_draw(_ctx, 3, 0);
			IntPtr nullSrv = IntPtr.Zero;
			_psSetSRV(_ctx, 0, 1, ref nullSrv);

			_copyRes(_ctx, _stgTex, _dstTex);
			hr = _map(_ctx, _stgTex, 0, 1 /*READ*/, 0, out D3D11_MAPPED_SUBRESOURCE mapped);
			if (hr != 0 || mapped.pData == IntPtr.Zero)
			{
				return false;
			}
			try
			{
				if ((_frameCounter++ % 30) == 0)
				{
					looksBlack = SampleIsAllBlack(mapped.pData, (int)mapped.RowPitch, dstW, dstH);
				}
				_ms.SetLength(0);
				using (var bmp = new Bitmap(dstW, dstH, (int)mapped.RowPitch, PixelFormat.Format32bppRgb, mapped.pData))
				{
					if (JpegCodec != null)
					{
						int q = Math.Max(40, Math.Min(95, quality));
						if (_encParams == null || _cachedQuality != q)
						{
							_encParams?.Dispose();
							_encParams = new EncoderParameters(1);
							_encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)q);
							_cachedQuality = q;
						}
						bmp.Save(_ms, JpegCodec, _encParams);
					}
					else
					{
						bmp.Save(_ms, ImageFormat.Jpeg);
					}
				}
				length = (int)_ms.Length;
				if (length <= 0)
				{
					return false;
				}
				buffer = _ms.GetBuffer();
				return true;
			}
			finally
			{
				_unmap(_ctx, _stgTex, 0);
			}
		}
		finally
		{
			SafeRelease(ref srv);
			SafeRelease(ref tex);
			SafeRelease(ref access);
			SafeRelease(ref surface);
			CloseAndRelease(ref latest);
		}
	}

	private void EnsureSrvCopy(int w, int h)
	{
		if (_srvCopyTex != IntPtr.Zero && _srvCopyW == w && _srvCopyH == h)
		{
			return;
		}
		SafeRelease(ref _srvCopyTex);
		var desc = new D3D11_TEXTURE2D_DESC
		{
			Width = (uint)w,
			Height = (uint)h,
			MipLevels = 1,
			ArraySize = 1,
			Format = Bgra8Format,
			SampleCount = 1,
			Usage = 0,
			BindFlags = 0x8 // SRV
		};
		_createTex(_dev, ref desc, IntPtr.Zero, out _srvCopyTex);
		_srvCopyW = w;
		_srvCopyH = h;
	}

	private void EnsureTargets(int w, int h)
	{
		if (_dstTex != IntPtr.Zero && _dstW == w && _dstH == h)
		{
			return;
		}
		SafeRelease(ref _rtv);
		SafeRelease(ref _dstTex);
		SafeRelease(ref _stgTex);

		var dstDesc = new D3D11_TEXTURE2D_DESC
		{
			Width = (uint)w,
			Height = (uint)h,
			MipLevels = 1,
			ArraySize = 1,
			Format = Bgra8Format,
			SampleCount = 1,
			Usage = 0,
			BindFlags = 0x20 // RTV
		};
		var stgDesc = new D3D11_TEXTURE2D_DESC
		{
			Width = (uint)w,
			Height = (uint)h,
			MipLevels = 1,
			ArraySize = 1,
			Format = Bgra8Format,
			SampleCount = 1,
			Usage = 3, // STAGING
			CPUAccessFlags = 0x20000 // READ
		};
		_createTex(_dev, ref dstDesc, IntPtr.Zero, out _dstTex);
		_createRTV(_dev, _dstTex, IntPtr.Zero, out _rtv);
		_createTex(_dev, ref stgDesc, IntPtr.Zero, out _stgTex);
		_dstW = w;
		_dstH = h;
	}

	private static bool SampleIsAllBlack(IntPtr pData, int rowPitch, int w, int h)
	{
		if (pData == IntPtr.Zero || rowPitch < w * 4 || w < 5 || h < 5)
		{
			return false;
		}
		int[] xs = { w / 5, w / 2, w * 4 / 5 };
		int[] ys = { h / 5, h / 2, h * 4 / 5 };
		foreach (int y in ys)
		{
			int rowOff = y * rowPitch;
			foreach (int x in xs)
			{
				int bgra = Marshal.ReadInt32(pData, rowOff + x * 4);
				int b = bgra & 0xFF;
				int g = (bgra >> 8) & 0xFF;
				int r = (bgra >> 16) & 0xFF;
				if (r > 4 || g > 4 || b > 4)
				{
					return false;
				}
			}
		}
		return true;
	}

	private static IntPtr GetActivationFactory(string className, Guid iid, out int hr)
	{
		IntPtr hs = IntPtr.Zero;
		hr = WindowsCreateString(className, className.Length, out hs);
		if (hr != 0 || hs == IntPtr.Zero)
		{
			return IntPtr.Zero;
		}
		try
		{
			hr = RoGetActivationFactory(hs, ref iid, out IntPtr factory);
			return hr == 0 ? factory : IntPtr.Zero;
		}
		finally
		{
			WindowsDeleteString(hs);
		}
	}

	private static T Vtbl<T>(IntPtr obj, int index)
	{
		IntPtr vtbl = Marshal.ReadIntPtr(obj);
		IntPtr fn = Marshal.ReadIntPtr(vtbl, index * IntPtr.Size);
		return (T)(object)Marshal.GetDelegateForFunctionPointer(fn, typeof(T));
	}

	private static void CloseAndRelease(ref IntPtr ptr)
	{
		if (ptr == IntPtr.Zero)
		{
			return;
		}
		try
		{
			Guid iidClose = IidClosable;
			if (Marshal.QueryInterface(ptr, ref iidClose, out IntPtr closable) == 0 && closable != IntPtr.Zero)
			{
				try { Vtbl<CloseDelegate>(closable, 6)(closable); } catch { }
				Marshal.Release(closable);
			}
		}
		catch
		{
		}
		SafeRelease(ref ptr);
	}

	private static void SafeRelease(ref IntPtr ptr)
	{
		if (ptr != IntPtr.Zero)
		{
			try { Marshal.Release(ptr); } catch { }
			ptr = IntPtr.Zero;
		}
	}

	public void Dispose()
	{
		CloseAndRelease(ref _session);
		CloseAndRelease(ref _pool);
		SafeRelease(ref _item);
		SafeRelease(ref _rtv);
		SafeRelease(ref _dstTex);
		SafeRelease(ref _stgTex);
		SafeRelease(ref _srvCopyTex);
		SafeRelease(ref _smp);
		SafeRelease(ref _ps);
		SafeRelease(ref _vs);
		SafeRelease(ref _winrtDev);
		SafeRelease(ref _dxgiDev);
		SafeRelease(ref _ctx);
		SafeRelease(ref _dev);
		_encParams?.Dispose();
		_encParams = null;
		_ms.Dispose();
	}
}
