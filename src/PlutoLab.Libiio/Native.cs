using System.Reflection;
using System.Runtime.InteropServices;

namespace PlutoLab.Libiio;

/// <summary>Minimal libiio 0.x C API surface.</summary>
internal static partial class Native
{
    private const string Lib = "libiio";

    static Native() => NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, Resolve);

    private static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
    {
        if (name != Lib) return IntPtr.Zero;
        foreach (var candidate in OperatingSystem.IsWindows() ? new[] { "libiio.dll" } : ["libiio.so.0", "libiio.so"])
            if (NativeLibrary.TryLoad(candidate, asm, path, out var h)) return h;
        return IntPtr.Zero;
    }

    [LibraryImport(Lib)] internal static partial void iio_library_get_version(out uint major, out uint minor, IntPtr gitTag8);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial IntPtr iio_create_context_from_uri(string uri);
    [LibraryImport(Lib)] internal static partial void iio_context_destroy(IntPtr ctx);
    [LibraryImport(Lib)] internal static partial int iio_context_set_timeout(IntPtr ctx, uint ms);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial IntPtr iio_context_get_attr_value(IntPtr ctx, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial IntPtr iio_context_find_device(IntPtr ctx, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial IntPtr iio_device_find_channel(IntPtr dev, string name, [MarshalAs(UnmanagedType.I1)] bool output);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint iio_channel_attr_read(IntPtr ch, string attr, Span<byte> dst, nuint len);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint iio_channel_attr_write(IntPtr ch, string attr, string value);
    [LibraryImport(Lib)] internal static partial void iio_channel_enable(IntPtr ch);
    [LibraryImport(Lib)] internal static partial void iio_channel_disable(IntPtr ch);
    [LibraryImport(Lib)] internal static partial int iio_device_set_kernel_buffers_count(IntPtr dev, uint count);
    [LibraryImport(Lib)] internal static partial IntPtr iio_device_create_buffer(IntPtr dev, nuint samples, [MarshalAs(UnmanagedType.I1)] bool cyclic);
    [LibraryImport(Lib)] internal static partial void iio_buffer_destroy(IntPtr buf);
    [LibraryImport(Lib)] internal static partial nint iio_buffer_refill(IntPtr buf);
    [LibraryImport(Lib)] internal static partial nint iio_buffer_push(IntPtr buf);
    [LibraryImport(Lib)] internal static partial IntPtr iio_buffer_first(IntPtr buf, IntPtr ch);
    [LibraryImport(Lib)] internal static partial IntPtr iio_buffer_end(IntPtr buf);
    [LibraryImport(Lib)] internal static partial nint iio_buffer_step(IntPtr buf);
}
