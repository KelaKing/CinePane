using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CinePane.Playback;

internal interface IMediaInput
{
    long Length { get; }
    int Read(Span<byte> destination);
    long Seek(long offset);
    void Cancel();
}

internal static unsafe class Mpv
{
    internal const string Library = "libmpv-2.dll";
    internal const string StreamUri = "jfmedia://movie";
    private const CallingConvention C = CallingConvention.Cdecl;

    internal enum Format { String = 1, Flag = 3, Double = 5 }
    internal enum EventId { None = 0, Shutdown = 1, Reply = 5, Start = 6, End = 7, Loaded = 8, Restart = 21, Property = 22, Overflow = 24 }
    internal enum ParamId { Api = 1, D3D11Device = 21, D3D11Target = 22 }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Event
    {
        internal EventId Id;
        internal int Error;
        internal ulong UserData;
        internal nint Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Property
    {
        internal nint Name;
        internal Format Format;
        internal void* Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EndFile
    {
        internal int Reason;
        internal int Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Param(ParamId type, void* data)
    {
        internal ParamId Type = type;
        internal void* Data = data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamInfo
    {
        internal nint Cookie;
        internal delegate* unmanaged[Cdecl]<nint, byte*, ulong, long> Read;
        internal delegate* unmanaged[Cdecl]<nint, long, long> Seek;
        internal delegate* unmanaged[Cdecl]<nint, long> Size;
        internal delegate* unmanaged[Cdecl]<nint, void> Close;
        internal delegate* unmanaged[Cdecl]<nint, void> Cancel;
    }

    [UnmanagedFunctionPointer(C)]
    internal delegate void Notify(nint data);

    [DllImport(Library, CallingConvention = C)]
    internal static extern uint mpv_client_api_version();
    [DllImport(Library, CallingConvention = C)]
    internal static extern nint mpv_create();
    [DllImport(Library, CallingConvention = C)]
    internal static extern int mpv_initialize(nint handle);
    [DllImport(Library, CallingConvention = C)]
    internal static extern void mpv_destroy(nint handle);
    [DllImport(Library, CallingConvention = C)]
    internal static extern void mpv_terminate_destroy(nint handle);
    [DllImport(Library, CallingConvention = C)]
    private static extern int mpv_stream_cb_add_ro(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string protocol,
        nint data, delegate* unmanaged[Cdecl]<nint, nint, StreamInfo*, int> open);
    [DllImport(Library, CallingConvention = C)]
    private static extern nint mpv_error_string(int status);
    [DllImport(Library, CallingConvention = C)]
    internal static extern int mpv_set_option_string(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Library, CallingConvention = C)]
    internal static extern int mpv_command_async(nint handle, ulong id, nint* args);
    [DllImport(Library, CallingConvention = C)]
    internal static extern int mpv_observe_property(nint handle, ulong id,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, Format format);
    [DllImport(Library, CallingConvention = C)]
    internal static extern Event* mpv_wait_event(nint handle, double timeout);
    [DllImport(Library, CallingConvention = C)]
    internal static extern int mpv_render_context_create(out nint renderer, nint handle, Param* parameters);
    [DllImport(Library, CallingConvention = C)]
    internal static extern void mpv_render_context_set_update_callback(nint renderer, Notify? callback, nint data);
    [DllImport(Library, CallingConvention = C)]
    internal static extern ulong mpv_render_context_update(nint renderer);
    [DllImport(Library, CallingConvention = C)]
    internal static extern int mpv_render_context_render(nint renderer, Param* parameters);
    [DllImport(Library, CallingConvention = C)]
    internal static extern void mpv_render_context_report_swap(nint renderer);
    [DllImport(Library, CallingConvention = C)]
    internal static extern void mpv_render_context_free(nint renderer);

    internal static void RegisterStream(nint handle, GCHandle input) =>
        Check(mpv_stream_cb_add_ro(handle, "jfmedia", GCHandle.ToIntPtr(input), &OpenStream), "Register media input");

    private static IMediaInput Input(nint cookie) => (IMediaInput)GCHandle.FromIntPtr(cookie).Target!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OpenStream(nint cookie, nint uri, StreamInfo* info)
    {
        if (Marshal.PtrToStringUTF8(uri) != StreamUri) return -13; // MPV_ERROR_LOADING_FAILED
        *info = new StreamInfo
        {
            Cookie = cookie, Read = &ReadStream, Seek = &SeekStream, Size = &StreamSize,
            Close = &CancelStream, Cancel = &CancelStream
        };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long ReadStream(nint cookie, byte* buffer, ulong count) =>
        Input(cookie).Read(new Span<byte>(buffer, (int)Math.Min(count, int.MaxValue)));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long SeekStream(nint cookie, long offset) => Input(cookie).Seek(offset);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long StreamSize(nint cookie) => Input(cookie).Length;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void CancelStream(nint cookie) => Input(cookie).Cancel();

    internal static void Check(int result, string operation)
    {
        if (result < 0)
            throw new InvalidOperationException($"{operation}：{Marshal.PtrToStringUTF8(mpv_error_string(result))} ({result})");
    }
}
