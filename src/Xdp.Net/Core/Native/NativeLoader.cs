using System;
using System.Runtime.InteropServices;

namespace Xdp.Net.Core.Native;

/// <summary>
/// Dynamic loader for native libraries using <see cref="NativeLibrary"/>.
/// Resolves libxdp and libbpf paths at runtime, mirroring LoadLibrary / dlopen semantics.
/// </summary>
public static class NativeLoader
{
    private static nint _libXdpHandle;
    private static nint _libBpfHandle;
    private static readonly object _lock = new();

    /// <summary>
    /// Registers a DllImport resolver for all assemblies in the current AppDomain
    /// so that <c>libxdp</c> and <c>libbpf</c> are resolved to the actual .so files.
    /// Call once at application startup (or the first AfXdpSocket creation
    /// will call it automatically).
    /// </summary>
    public static void Initialize()
    {
        lock (_lock)
        {
            if (_libXdpHandle != nint.Zero)
                return;

            NativeLibrary.SetDllImportResolver(
                typeof(NativeLoader).Assembly,
                ResolveLibrary);
        }
    }

    private static nint ResolveLibrary(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        return libraryName switch
        {
            "libxdp" => LoadLibXdp(),
            "libbpf" => LoadLibBpf(),
            "libc"   => LoadLibC(),
            _        => nint.Zero
        };
    }

    private static nint LoadLibXdp()
    {
        if (_libXdpHandle != nint.Zero)
            return _libXdpHandle;

        // Search order: library path overridden via env var, then standard paths
        string? envPath = Environment.GetEnvironmentVariable("LIBXDP_PATH");

        string[] candidates = envPath is not null
            ? [envPath, "libxdp.so.1", "libxdp.so"]
            : ["libxdp.so.1", "libxdp.so", "/usr/lib/x86_64-linux-gnu/libxdp.so.1",
               "/usr/local/lib/libxdp.so.1", "/usr/lib/libxdp.so.1"];

        foreach (string candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out nint handle))
            {
                _libXdpHandle = handle;
                return handle;
            }
        }

        throw new DllNotFoundException(
            "libxdp could not be found. Install xdp-tools (e.g. apt install libxdp-dev) " +
            "or set the LIBXDP_PATH environment variable to the full path of the .so file.");
    }

    private static nint LoadLibBpf()
    {
        if (_libBpfHandle != nint.Zero)
            return _libBpfHandle;

        string? envPath = Environment.GetEnvironmentVariable("LIBBPF_PATH");

        string[] candidates = envPath is not null
            ? [envPath, "libbpf.so.1", "libbpf.so"]
            : ["libbpf.so.1", "libbpf.so", "/usr/lib/x86_64-linux-gnu/libbpf.so.1",
               "/usr/local/lib/libbpf.so.1", "/usr/lib/libbpf.so.1"];

        foreach (string candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out nint handle))
            {
                _libBpfHandle = handle;
                return handle;
            }
        }

        throw new DllNotFoundException(
            "libbpf could not be found. Install libbpf (e.g. apt install libbpf-dev) " +
            "or set the LIBBPF_PATH environment variable.");
    }

    private static nint LoadLibC()
    {
        // libc is always present; use the versioned name for robustness
        if (NativeLibrary.TryLoad("libc.so.6", out nint handle) ||
            NativeLibrary.TryLoad("libc.so",   out handle))
            return handle;

        throw new DllNotFoundException("libc.so could not be loaded.");
    }

    /// <summary>
    /// Resolves a specific exported symbol from libxdp at runtime.
    /// Useful for optional features that may not be present in older versions.
    /// </summary>
    public static bool TryGetExport(string symbolName, out nint address)
    {
        nint lib = LoadLibXdp();
        return NativeLibrary.TryGetExport(lib, symbolName, out address);
    }
}
