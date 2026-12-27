using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static CinePane.Playback.Mpv;

namespace CinePane.Playback;

internal sealed unsafe class Player : IDisposable
{
    internal readonly record struct Surface(uint Width, uint Height, float ScaleX, float ScaleY);

    private readonly AutoResetEvent wake = new(false);
    private readonly object sizeLock = new();
    private readonly Notify notify;
    private readonly Thread thread;
    private Surface target;
    private volatile bool stopping;
    private long presented;
    private nint handle, renderer;
    private GCHandle input;
    private ID3D11Device? device;
    private IDXGISwapChain2? chain;

    internal nint SwapChain => chain!.NativePointer;
    internal long Presented => Interlocked.Read(ref presented);
    internal volatile string? RenderError;
    internal string Api { get; private set; } = "";
    internal string Decoder { get; private set; } = "Waiting for decoder";
    internal string Subtitle { get; private set; } = "Off";
    internal double Position { get; private set; }
    internal double Duration { get; private set; }
    internal bool Paused { get; private set; }
    internal bool Muted { get; private set; }
    internal double Volume { get; private set; } = 100;
    internal bool Loaded { get; private set; }
    internal bool Restarted { get; private set; }
    internal bool Ended { get; private set; }

    internal Player(Surface size, IMediaInput? media = null)
    {
        target = size;
        notify = _ => wake.Set();
        thread = new Thread(RenderLoop) { IsBackground = true, Name = "libmpv D3D11" };
        try
        {
            uint version = mpv_client_api_version();
            Api = $"{version >> 16}.{version & 0xffff}";
            if ((version >> 16) != 2 || (version & 0xffff) < 6)
                throw new NotSupportedException($"libmpv API {Api} is unsupported; use 2.6 or newer 2.x with D3D11 support.");

            handle = mpv_create();
            if (handle == 0) throw new InvalidOperationException("Could not create the mpv instance.");
            Option("config", "no");
            Option("load-scripts", "no");
            Option("osc", "no");
            Option("vo", "libmpv");
            Option("hwdec", "d3d11va");
            Option("sub-pos", "72");
            Option("sub-font-size", "32");
            Option("slang", "zh,chi,zho,eng");
            if (media != null)
            {
                Option("access-references", "no");
                Option("sub-auto", "no");
                Option("cache", "yes");
            }
            Check(mpv_initialize(handle), "Initialize mpv");
            if (media != null)
            {
                input = GCHandle.Alloc(media);
                RegisterStream(handle, input);
            }
            Observe("pause", Mpv.Format.Flag);
            Observe("mute", Mpv.Format.Flag);
            Observe("volume", Mpv.Format.Double);
            Observe("time-pos", Mpv.Format.Double);
            Observe("duration", Mpv.Format.Double);
            Observe("hwdec-current", Mpv.Format.String);
            Observe("sid", Mpv.Format.String);

            device = D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                FeatureLevel.Level_11_1, FeatureLevel.Level_11_0);
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
            using var swap = factory.CreateSwapChainForComposition(device,
                new SwapChainDescription1(size.Width, size.Height, swapEffect: SwapEffect.FlipSequential));
            chain = swap.QueryInterface<IDXGISwapChain2>();
            chain.MatrixTransform = Matrix3x2.CreateScale(1 / size.ScaleX, 1 / size.ScaleY);

            // Both native D3D11 parameter structs contain a single COM pointer, not the COM object itself.
            nint devicePtr = device.NativePointer;
            fixed (byte* api = "d3d11"u8)
            {
                Param* init = stackalloc Param[] { new(ParamId.Api, api), new(ParamId.D3D11Device, &devicePtr), default };
                Check(mpv_render_context_create(out renderer, handle, init), "Create the libmpv D3D11 renderer");
            }
            mpv_render_context_set_update_callback(renderer, notify, 0);
            thread.Start();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Option(string name, string value) => Check(mpv_set_option_string(handle, name, value), name);
    private void Observe(string name, Mpv.Format format) => Check(mpv_observe_property(handle, 0, name, format), name);

    internal void Resize(Surface size)
    {
        lock (sizeLock) target = size;
        wake.Set();
    }

    private void RenderLoop()
    {
        try
        {
            var swap = chain!;
            Surface current = default;
            while (true)
            {
                wake.WaitOne();
                if (stopping) return;
                Surface next;
                lock (sizeLock) next = target;
                bool changed = current != next;
                bool frame = (mpv_render_context_update(renderer) & 1) != 0;
                if (!frame && (!changed || presented == 0)) continue;
                if (changed)
                {
                    if (swap.Description1.Width != next.Width || swap.Description1.Height != next.Height)
                        swap.ResizeBuffers(2, next.Width, next.Height).CheckError();
                    swap.MatrixTransform = Matrix3x2.CreateScale(1 / next.ScaleX, 1 / next.ScaleY);
                    current = next;
                }
                Draw(swap);
            }
        }
        catch (Exception ex) when (ex is SharpGenException or InvalidOperationException or COMException)
        {
            RenderError = $"Rendering interrupted (0x{ex.HResult:X8}): {ex.Message}";
        }
    }

    private void Draw(IDXGISwapChain2 swap)
    {
        using var texture = swap.GetBuffer<ID3D11Texture2D>(0);
        nint targetPtr = texture.NativePointer;
        Param* draw = stackalloc Param[] { new(ParamId.D3D11Target, &targetPtr), default };
        Check(mpv_render_context_render(renderer, draw), "Render video");
        var result = swap.Present(1);
        result.CheckError();
        mpv_render_context_report_swap(renderer);
        if (result.Code == 0) Interlocked.Increment(ref presented);
    }

    internal void Command(params string[] args)
    {
        nint* argv = stackalloc nint[args.Length + 1];
        int used = 0;
        try
        {
            for (; used < args.Length; used++)
                argv[used] = Marshal.StringToCoTaskMemUTF8(args[used]);
            argv[used] = 0;
            Check(mpv_command_async(handle, args[0] == "loadfile" ? 1UL : 0UL, argv), args[0]);
        }
        finally
        {
            for (int i = 0; i < used; i++) Marshal.FreeCoTaskMem(argv[i]);
        }
    }

    internal void Poll()
    {
        Restarted = false;
        while (true)
        {
            var ev = mpv_wait_event(handle, 0);
            switch (ev->Id)
            {
                case EventId.None: return;
                case EventId.Reply:
                    Check(ev->Error, ev->UserData == 1 ? "Open video" : "Playback command");
                    break;
                case EventId.Start:
                    Loaded = false;
                    Ended = false;
                    Position = Duration = 0;
                    break;
                case EventId.Loaded:
                    Loaded = true;
                    break;
                case EventId.Restart:
                    Restarted = true;
                    break;
                case EventId.End:
                    Loaded = false;
                    var end = (EndFile*)ev->Data;
                    Ended = end->Reason == 0;
                    Check(end->Error, "Playback failed");
                    if (input.IsAllocated && !Ended) throw new InvalidOperationException("Remote playback stopped unexpectedly.");
                    break;
                case EventId.Property:
                    ReadProperty((Property*)ev->Data);
                    break;
                case EventId.Overflow: throw new InvalidOperationException("The mpv event queue overflowed.");
                case EventId.Shutdown: throw new InvalidOperationException("mpv has shut down.");
            }
        }
    }

    private void ReadProperty(Property* p)
    {
        string? text = p->Format == Mpv.Format.String && p->Data != null
            ? Marshal.PtrToStringUTF8(*(nint*)p->Data) : null;
        switch (Marshal.PtrToStringUTF8(p->Name))
        {
            case "pause" when p->Format == Mpv.Format.Flag: Paused = *(int*)p->Data != 0; break;
            case "mute" when p->Format == Mpv.Format.Flag: Muted = *(int*)p->Data != 0; break;
            case "volume" when p->Format == Mpv.Format.Double: Volume = *(double*)p->Data; break;
            case "time-pos" when p->Format == Mpv.Format.Double: Position = *(double*)p->Data; break;
            case "duration" when p->Format == Mpv.Format.Double: Duration = *(double*)p->Data; break;
            case "hwdec-current": Decoder = text switch { null => "Waiting for decoder", "no" => "Software decoding", _ => text }; break;
            case "sid": Subtitle = text is null or "no" or "auto" ? "Off" : text; break;
        }
    }

    public void Dispose()
    {
        if (stopping) return;
        stopping = true;
        if (input.IsAllocated) ((IMediaInput)input.Target!).Cancel();
        wake.Set();
        if (thread.IsAlive) thread.Join();
        if (renderer != 0)
        {
            mpv_render_context_set_update_callback(renderer, null, 0);
            mpv_render_context_free(renderer);
        }
        if (input.IsAllocated)
        {
            // Registered protocols can outlive the client handle. Wait for the core before freeing the cookie.
            mpv_terminate_destroy(handle);
            input.Free();
        }
        else if (handle != 0) mpv_destroy(handle);
        GC.KeepAlive(notify);
        chain?.Dispose();
        device?.Dispose();
        wake.Dispose();
    }
}
