using System.Buffers;
using System.Reflection;
using System.Threading;

using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.ImGuiBackend.Helpers.D3D11;
using Dalamud.Logging.Internal;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Internal;

/// <summary>
/// Keeps Dalamud hidden from OBS Game Capture while a presentation layer such as NVIDIA Smooth Motion owns the game's
/// swap chain.
/// </summary>
/// <remarks>
/// With NVIDIA Smooth Motion, the game presents to a proxy swap chain (NvPresent64.dll). The driver generates extra
/// frames from the game's frames and presents all of them to the real DXGI swap chain from its own thread. Drawing
/// Dalamud onto the game's frame would bake it into what OBS sees. Instead, the main viewport is drawn into a
/// transparent layer (premultiplied alpha) on the game thread, and that layer is pasted onto every real frame from
/// the capture hiding hook, which sits underneath OBS on the system dxgi Present.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "StyleCop.CSharp.LayoutRules",
    "SA1519:Braces should not be omitted from multi-line child statement",
    Justification = "Multiple fixed/using scopes")]
internal sealed unsafe class CaptureHidingCompositor : IDisposable
{
    private const int LayerCount = 3;
    private const uint DxgiSharedResourceRead = 0x80000000;
    private const uint DxgiSharedResourceWrite = 1;
    private const int WaitTimeout = 0x102;
    private const long PresenterTimeoutMs = 500;

    private const string PasteShaderSource = """
        Texture2D layer : register(t0);
        SamplerState samp : register(s0);
        float4 ps_main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
        {
            return layer.Sample(samp, uv);
        }
        """;

    private static readonly ModuleLog Log = new("CaptureHiding");

    private readonly object presenterLock = new();

    // Game side (main thread).
    private readonly Layer[] layers = new Layer[LayerCount];
    private readonly Opened[] opened = new Opened[LayerCount];
    private ComPtr<ID3D11Device> gameDevice;
    private ComPtr<ID3D11DeviceContext> gameContext;
    private int layerWidth;
    private int layerHeight;
    private int writingIndex = -1;
    private bool redirecting;

    // Shared.
    private volatile int frontIndex = -1;
    private volatile int generation;
    private nint targetWindow;
    private long lastPresenterSeenTicks = long.MinValue;
    private volatile bool disabled;
    private bool disposed;

    // Presenter side (whatever thread presents the real swap chain), guarded by presenterLock.
    private int openedGeneration = -1;
    private ComPtr<ID3D11Device> presenterDevice;
    private ComPtr<ID3D11Device1> presenterDevice1;
    private ComPtr<ID3D11DeviceContext> presenterContext;
    private ComPtr<ID3D11Multithread> presenterMultithread;
    private ComPtr<ID3D11VertexShader> vertexShader;
    private ComPtr<ID3D11PixelShader> pixelShader;
    private ComPtr<ID3D11BlendState> blendState;
    private ComPtr<ID3D11SamplerState> samplerState;
    private ComPtr<ID3D11RasterizerState> rasterizerState;
    private D3D_FEATURE_LEVEL presenterFeatureLevel;
    private int pasteCount;
    private int otherWindowLogCount;

    /// <summary>Starts drawing the main viewport into the layer, if the real swap chain is being presented through
    /// the capture hiding hook. Call from the game thread, before rendering ImGui.</summary>
    /// <param name="backend">The DX11 backend.</param>
    /// <returns><c>true</c> if <see cref="EndOverlayFrame"/> must be called after rendering.</returns>
    public bool BeginOverlayFrame(Dx11Win32Backend backend)
    {
        if (this.disabled || this.disposed)
            return this.StopRedirecting("disabled");

        Volatile.Write(ref this.targetWindow, (nint)backend.WindowHandle.Value);

        if (Environment.TickCount64 - Interlocked.Read(ref this.lastPresenterSeenTicks) > PresenterTimeoutMs)
            return this.StopRedirecting("the real swap chain is not being presented through the capture hiding hook");

        try
        {
            DXGI_SWAP_CHAIN_DESC desc;
            backend.SwapChain->GetDesc(&desc).ThrowOnError();
            var width = (int)desc.BufferDesc.Width;
            var height = (int)desc.BufferDesc.Height;
            if (width < 1 || height < 1)
                return false;

            if (this.gameDevice.Get() != backend.Device || width != this.layerWidth || height != this.layerHeight)
                this.CreateLayers(backend, width, height);

            var index = this.AcquireWritableLayer();
            if (index < 0)
                return this.StopRedirecting("could not acquire a layer");

            var layer = this.layers[index];
            var clear = default(Float4);
            this.gameContext.Get()->ClearRenderTargetView(layer.Rtv, (float*)&clear);
            backend.Dx11Renderer.SetMainViewportRedirect(layer.Texture, layer.Rtv);
            this.writingIndex = index;

            if (!this.redirecting)
            {
                this.redirecting = true;
                Log.Information("Drawing Dalamud on a separate layer ({w}x{h}); it is pasted underneath OBS", width, height);
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to prepare the layer; Dalamud will be drawn normally");
            this.disabled = true;
            return this.StopRedirecting("error");
        }
    }

    /// <summary>Finishes the frame started by <see cref="BeginOverlayFrame"/> and publishes the layer.</summary>
    /// <param name="backend">The DX11 backend.</param>
    public void EndOverlayFrame(Dx11Win32Backend backend)
    {
        backend.Dx11Renderer.SetMainViewportRedirect(null, null);

        var index = this.writingIndex;
        this.writingIndex = -1;
        if (index < 0)
            return;

        this.gameContext.Get()->Flush();
        this.layers[index].Mutex->ReleaseSync(0);
        this.frontIndex = index;
    }

    /// <summary>Pastes the newest layer onto a frame about to be presented. Called from the capture hiding hook,
    /// on whatever thread presents.</summary>
    /// <param name="swapChain">The swap chain being presented.</param>
    /// <param name="flags">The present flags.</param>
    public void OnRealPresent(IDXGISwapChain* swapChain, uint flags)
    {
        if (this.disabled || (flags & DXGI.DXGI_PRESENT_TEST) != 0)
            return;

        var window = Volatile.Read(ref this.targetWindow);
        if (window == 0)
            return;

        try
        {
            DXGI_SWAP_CHAIN_DESC desc;
            if (swapChain->GetDesc(&desc).FAILED)
                return;

            if ((nint)desc.OutputWindow.Value != window)
            {
                // Dalamud's own viewport windows land here too. Log the first few for diagnostics.
                if (Interlocked.Increment(ref this.otherWindowLogCount) <= 3)
                {
                    Log.Information(
                        "Ignoring a Present for window {hwnd:X} ({w}x{h}); the game window is {game:X}",
                        (nint)desc.OutputWindow.Value,
                        desc.BufferDesc.Width,
                        desc.BufferDesc.Height,
                        window);
                }

                return;
            }

            lock (this.presenterLock)
            {
                if (this.disposed || this.disabled)
                    return;

                if (!this.EnsurePresenterDevice(swapChain, &desc))
                    return;

                Interlocked.Exchange(ref this.lastPresenterSeenTicks, Environment.TickCount64);
                this.Paste(swapChain);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to paste the layer; Dalamud will be drawn normally (and be visible in captures)");
            this.disabled = true;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (this.presenterLock)
        {
            if (this.disposed)
                return;

            this.disposed = true;
            this.ReleasePresenterResources();
            this.ReleaseLayers();
            this.gameContext.Reset();
            this.gameDevice.Reset();
        }
    }

    private static bool AreSameObject(IUnknown* a, IUnknown* b)
    {
        if (a is null || b is null)
            return false;

        using var ua = default(ComPtr<IUnknown>);
        using var ub = default(ComPtr<IUnknown>);
        fixed (Guid* iid = &IID.IID_IUnknown)
        {
            if (a->QueryInterface(iid, (void**)ua.GetAddressOf()).FAILED ||
                b->QueryInterface(iid, (void**)ub.GetAddressOf()).FAILED)
                return false;
        }

        return ua.Get() == ub.Get();
    }

    private static byte[] CompilePixelShader()
    {
        var source = System.Text.Encoding.ASCII.GetBytes(PasteShaderSource);
        var entry = "ps_main\0"u8;
        var target = "ps_5_0\0"u8;
        using var code = default(ComPtr<ID3DBlob>);
        using var errors = default(ComPtr<ID3DBlob>);
        HRESULT hr;
        fixed (byte* pSource = source)
        fixed (byte* pEntry = entry)
        fixed (byte* pTarget = target)
        {
            hr = DirectX.D3DCompile(
                pSource,
                (nuint)source.Length,
                null,
                null,
                null,
                (sbyte*)pEntry,
                (sbyte*)pTarget,
                0,
                0,
                code.GetAddressOf(),
                errors.GetAddressOf());
        }

        if (hr.FAILED)
        {
            var message = errors.IsEmpty()
                              ? string.Empty
                              : new string((sbyte*)errors.Get()->GetBufferPointer(), 0, (int)errors.Get()->GetBufferSize());
            throw new InvalidOperationException($"D3DCompile failed ({hr.Value:X8}): {message}");
        }

        return new ReadOnlySpan<byte>(code.Get()->GetBufferPointer(), (int)code.Get()->GetBufferSize()).ToArray();
    }

    private bool StopRedirecting(string reason)
    {
        if (this.redirecting)
        {
            this.redirecting = false;
            Log.Warning("Drawing Dalamud normally again ({reason}); it may be visible in captures", reason);
        }

        return false;
    }

    private void CreateLayers(Dx11Win32Backend backend, int width, int height)
    {
        lock (this.presenterLock)
        {
            this.ReleaseLayers();
            this.frontIndex = -1;
            this.generation++;

            if (this.gameDevice.Get() != backend.Device)
            {
                this.gameDevice.Reset();
                this.gameContext.Reset();
                this.gameDevice = new(backend.Device);
                this.gameContext = new(backend.DeviceContext);
            }

            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleDesc = new(1, 0),
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
                MiscFlags = (uint)(D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_SHARED_NTHANDLE |
                                   D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX),
            };

            for (var i = 0; i < LayerCount; i++)
            {
                ref var layer = ref this.layers[i];
                fixed (ID3D11Texture2D** pp = &layer.Texture)
                    this.gameDevice.Get()->CreateTexture2D(&desc, null, pp).ThrowOnError();

                fixed (ID3D11RenderTargetView** pp = &layer.Rtv)
                    this.gameDevice.Get()->CreateRenderTargetView((ID3D11Resource*)layer.Texture, null, pp).ThrowOnError();

                fixed (Guid* iid = &IID.IID_IDXGIKeyedMutex)
                fixed (IDXGIKeyedMutex** pp = &layer.Mutex)
                    layer.Texture->QueryInterface(iid, (void**)pp).ThrowOnError();

                using var resource = default(ComPtr<IDXGIResource1>);
                fixed (Guid* iid = &IID.IID_IDXGIResource1)
                    layer.Texture->QueryInterface(iid, (void**)resource.GetAddressOf()).ThrowOnError();

                HANDLE handle;
                resource.Get()->CreateSharedHandle(null, DxgiSharedResourceRead | DxgiSharedResourceWrite, null, &handle)
                        .ThrowOnError();
                layer.SharedHandle = handle;
            }

            this.layerWidth = width;
            this.layerHeight = height;
        }
    }

    private int AcquireWritableLayer()
    {
        var front = this.frontIndex;

        // The presenter only ever reads the front layer, so another one is normally free right away.
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < LayerCount; i++)
            {
                if (i == front)
                    continue;

                var hr = this.layers[i].Mutex->AcquireSync(0, pass == 0 ? 0u : 50u);
                if (hr == S.S_OK)
                    return i;
                if (hr.Value != WaitTimeout)
                    hr.ThrowOnError();
            }
        }

        return -1;
    }

    private bool EnsurePresenterDevice(IDXGISwapChain* swapChain, DXGI_SWAP_CHAIN_DESC* desc)
    {
        using var device = default(ComPtr<ID3D11Device>);
        fixed (Guid* iid = &IID.IID_ID3D11Device)
        {
            if (swapChain->GetDevice(iid, (void**)device.GetAddressOf()).FAILED)
            {
                Log.Warning("The real swap chain is not a D3D11 swap chain; capture hiding is unavailable this session");
                this.disabled = true;
                return false;
            }
        }

        if (device.Get() == this.presenterDevice.Get())
            return true;

        this.ReleasePresenterResources();

        var sameAsGame = AreSameObject((IUnknown*)device.Get(), (IUnknown*)this.gameDevice.Get());
        this.presenterDevice = new(device.Get());
        fixed (ID3D11DeviceContext** pp = &this.presenterContext.GetPinnableReference())
            device.Get()->GetImmediateContext(pp);

        fixed (Guid* iid = &IID.IID_ID3D11Device1)
        fixed (ID3D11Device1** pp = &this.presenterDevice1.GetPinnableReference())
            device.Get()->QueryInterface(iid, (void**)pp).ThrowOnError();

        var isProtected = false;
        fixed (Guid* iid = &IID.IID_ID3D11Multithread)
        fixed (ID3D11Multithread** pp = &this.presenterMultithread.GetPinnableReference())
        {
            if (this.presenterContext.Get()->QueryInterface(iid, (void**)pp).SUCCEEDED)
                isProtected = this.presenterMultithread.Get()->GetMultithreadProtected();
        }

        if (!isProtected)
            this.presenterMultithread.Reset();

        Log.Information(
            "Real swap chain {sc}: {w}x{h} {fmt}, {n} buffers, device {dev} ({same}, multithread protected: {mt})",
            Util.DescribeAddress((nint)swapChain),
            desc->BufferDesc.Width,
            desc->BufferDesc.Height,
            desc->BufferDesc.Format,
            desc->BufferCount,
            Util.DescribeAddress((nint)device.Get()),
            sameAsGame ? "same as the game's" : "separate from the game's",
            isProtected);

        if (sameAsGame && !isProtected)
        {
            // The game thread uses this device's immediate context at the same time; drawing here is not safe.
            Log.Warning("The real swap chain shares the game's device without multithread protection; capture hiding is unavailable this session");
            this.disabled = true;
            this.ReleasePresenterResources();
            return false;
        }

        this.presenterFeatureLevel = device.Get()->GetFeatureLevel();
        this.CreatePasteResources();
        return true;
    }

    private void CreatePasteResources()
    {
        var device = this.presenterDevice.Get();

        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("blur-fullscreen.vs.bytes")!)
        {
            var array = ArrayPool<byte>.Shared.Rent((int)stream.Length);
            try
            {
                stream.ReadExactly(array, 0, (int)stream.Length);
                fixed (byte* p = array)
                fixed (ID3D11VertexShader** pp = &this.vertexShader.GetPinnableReference())
                    device->CreateVertexShader(p, (nuint)stream.Length, null, pp).ThrowOnError();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(array);
            }
        }

        var ps = CompilePixelShader();
        fixed (byte* p = ps)
        fixed (ID3D11PixelShader** pp = &this.pixelShader.GetPinnableReference())
            device->CreatePixelShader(p, (nuint)ps.Length, null, pp).ThrowOnError();

        // The layer is premultiplied. Keep the destination alpha: FFXIV keeps data there.
        var blendDesc = default(D3D11_BLEND_DESC);
        blendDesc.RenderTarget[0] = new()
        {
            BlendEnable = true,
            SrcBlend = D3D11_BLEND.D3D11_BLEND_ONE,
            DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
            BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
            SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ZERO,
            DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
            BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
            RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
        };
        fixed (ID3D11BlendState** pp = &this.blendState.GetPinnableReference())
            device->CreateBlendState(&blendDesc, pp).ThrowOnError();

        var samplerDesc = new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
            MaxLOD = D3D11.D3D11_FLOAT32_MAX,
        };
        fixed (ID3D11SamplerState** pp = &this.samplerState.GetPinnableReference())
            device->CreateSamplerState(&samplerDesc, pp).ThrowOnError();

        var rasterizerDesc = new D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
            DepthClipEnable = true,
        };
        fixed (ID3D11RasterizerState** pp = &this.rasterizerState.GetPinnableReference())
            device->CreateRasterizerState(&rasterizerDesc, pp).ThrowOnError();
    }

    private bool OpenLayers()
    {
        var gen = this.generation;
        if (gen == this.openedGeneration)
            return true;

        this.ReleaseOpened();
        if (this.layers[0].SharedHandle == HANDLE.NULL)
            return false;

        for (var i = 0; i < LayerCount; i++)
        {
            ref var o = ref this.opened[i];
            fixed (Guid* iid = &IID.IID_ID3D11Texture2D)
            fixed (ID3D11Texture2D** pp = &o.Texture)
                this.presenterDevice1.Get()->OpenSharedResource1(this.layers[i].SharedHandle, iid, (void**)pp).ThrowOnError();

            fixed (Guid* iid = &IID.IID_IDXGIKeyedMutex)
            fixed (IDXGIKeyedMutex** pp = &o.Mutex)
                o.Texture->QueryInterface(iid, (void**)pp).ThrowOnError();

            fixed (ID3D11ShaderResourceView** pp = &o.Srv)
                this.presenterDevice.Get()->CreateShaderResourceView((ID3D11Resource*)o.Texture, null, pp).ThrowOnError();
        }

        this.openedGeneration = gen;
        Log.Information("Opened the layer on the presenting device");
        return true;
    }

    private void Paste(IDXGISwapChain* swapChain)
    {
        if (!this.OpenLayers())
            return;

        // The game may publish a newer layer and start writing to the one we picked; retry with the newer one.
        var index = -1;
        for (var attempt = 0; attempt < 3 && index < 0; attempt++)
        {
            var front = this.frontIndex;
            if (front < 0)
                return;

            var hr = this.opened[front].Mutex->AcquireSync(0, 2);
            if (hr == S.S_OK)
                index = front;
            else if (hr.Value != WaitTimeout)
                hr.ThrowOnError();
        }

        if (index < 0)
            return;

        var multithread = this.presenterMultithread.Get();
        if (multithread is not null)
            multithread->Enter();

        try
        {
            var ctx = this.presenterContext.Get();
            using var backup = new D3D11DeviceContextStateBackup(this.presenterFeatureLevel, ctx);

            // Never keep references to the back buffers: that would make ResizeBuffers fail.
            using var backBuffer = default(ComPtr<ID3D11Texture2D>);
            fixed (Guid* iid = &IID.IID_ID3D11Texture2D)
                swapChain->GetBuffer(0, iid, (void**)backBuffer.GetAddressOf()).ThrowOnError();

            D3D11_TEXTURE2D_DESC bbDesc;
            backBuffer.Get()->GetDesc(&bbDesc);

            using var rtv = default(ComPtr<ID3D11RenderTargetView>);
            this.presenterDevice.Get()->CreateRenderTargetView((ID3D11Resource*)backBuffer.Get(), null, rtv.GetAddressOf())
                .ThrowOnError();

            var viewport = new D3D11_VIEWPORT(0, 0, bbDesc.Width, bbDesc.Height);
            var pRtv = rtv.Get();
            var srv = this.opened[index].Srv;
            var sampler = this.samplerState.Get();
            var blendFactor = default(Float4);

            ctx->OMSetRenderTargets(1, &pRtv, null);
            ctx->OMSetBlendState(this.blendState.Get(), (float*)&blendFactor, 0xFFFFFFFF);
            ctx->OMSetDepthStencilState(null, 0);
            ctx->RSSetViewports(1, &viewport);
            ctx->RSSetState(this.rasterizerState.Get());
            ctx->IASetInputLayout(null);
            ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->GSSetShader(null, null, 0);
            ctx->HSSetShader(null, null, 0);
            ctx->DSSetShader(null, null, 0);
            ctx->VSSetShader(this.vertexShader.Get(), null, 0);
            ctx->PSSetShader(this.pixelShader.Get(), null, 0);
            ctx->PSSetShaderResources(0, 1, &srv);
            ctx->PSSetSamplers(0, 1, &sampler);
            ctx->Draw(3, 0);

            ID3D11ShaderResourceView* nullSrv = null;
            ctx->PSSetShaderResources(0, 1, &nullSrv);
            ctx->OMSetRenderTargets(0, null, null);
        }
        finally
        {
            if (multithread is not null)
                multithread->Leave();

            this.opened[index].Mutex->ReleaseSync(0);
        }

        if (this.pasteCount++ == 0)
            Log.Information("Pasted the first layer onto a real frame");
    }

    private void ReleaseOpened()
    {
        for (var i = 0; i < LayerCount; i++)
        {
            ref var o = ref this.opened[i];
            if (o.Srv is not null) o.Srv->Release();
            if (o.Mutex is not null) o.Mutex->Release();
            if (o.Texture is not null) o.Texture->Release();
            o = default;
        }

        this.openedGeneration = -1;
    }

    private void ReleasePresenterResources()
    {
        this.ReleaseOpened();
        this.rasterizerState.Reset();
        this.samplerState.Reset();
        this.blendState.Reset();
        this.pixelShader.Reset();
        this.vertexShader.Reset();
        this.presenterMultithread.Reset();
        this.presenterContext.Reset();
        this.presenterDevice1.Reset();
        this.presenterDevice.Reset();
    }

    private void ReleaseLayers()
    {
        for (var i = 0; i < LayerCount; i++)
        {
            ref var layer = ref this.layers[i];
            if (layer.SharedHandle != HANDLE.NULL) TerraFX.Interop.Windows.Windows.CloseHandle(layer.SharedHandle);
            if (layer.Rtv is not null) layer.Rtv->Release();
            if (layer.Mutex is not null) layer.Mutex->Release();
            if (layer.Texture is not null) layer.Texture->Release();
            layer = default;
        }

        this.layerWidth = this.layerHeight = 0;
    }

    private struct Layer
    {
        public ID3D11Texture2D* Texture;
        public ID3D11RenderTargetView* Rtv;
        public IDXGIKeyedMutex* Mutex;
        public HANDLE SharedHandle;
    }

    private struct Opened
    {
        public ID3D11Texture2D* Texture;
        public IDXGIKeyedMutex* Mutex;
        public ID3D11ShaderResourceView* Srv;
    }

    private struct Float4
    {
        public float X;
        public float Y;
        public float Z;
        public float W;
    }
}
