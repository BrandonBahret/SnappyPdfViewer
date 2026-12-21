using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media.Effects;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Compiles HLSL pixel shaders on demand through the Windows-provided d3dcompiler_47.dll.
/// <para>
/// WPF's <see cref="ShaderEffect"/> consumes precompiled Direct3D 9 bytecode (ps_2_0 / ps_3_0),
/// normally produced by fxc.exe. Because the shader compiler is not part of the .NET SDK and
/// fxc.exe is often absent, the small effect sources are compiled in-process at first use
/// instead. Failures (missing DLL, compile error, unsupported profile) are non-fatal: callers
/// receive null and simply leave the effect off.
/// </para>
/// </summary>
internal static class ShaderCompiler
{
    // D3DCOMPILE_OPTIMIZATION_LEVEL3 keeps ps_2_0 shaders inside the 64 arithmetic-slot limit.
    private const uint OptimizationLevel3 = 1 << 15;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, PixelShader?> Cache = new(StringComparer.Ordinal);

    /// <summary>Last compile diagnostic (D3DCompile error text), for debugging only.</summary>
    public static string? LastError { get; private set; }

    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern int D3DCompile(
        byte[] pSrcData,
        IntPtr srcDataSize,
        string? pSourceName,
        IntPtr pDefines,
        IntPtr pInclude,
        string pEntrypoint,
        string pTarget,
        uint flags1,
        uint flags2,
        out IntPtr code,
        out IntPtr errorMsgs);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr GetBufferPointerDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate UIntPtr GetBufferSizeDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(IntPtr self);

    /// <summary>
    /// Returns a frozen <see cref="PixelShader"/> built from <paramref name="hlsl"/> (entry point
    /// <c>main</c>), or null when the shader cannot be compiled on this machine. Repeated calls
    /// with the same key reuse the compiled shader.
    /// </summary>
    public static PixelShader? Compile(string cacheKey, string hlsl, string profile = "ps_2_0")
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(cacheKey, out var cached)) return cached;

            PixelShader? shader = null;
            try
            {
                byte[]? bytecode = CompileBytecode(hlsl, profile);
                if (bytecode is not null)
                {
                    shader = new PixelShader();
                    using var stream = new MemoryStream(bytecode, writable: false);
                    shader.SetStreamSource(stream);
                    shader.Freeze();
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
            {
                LastError = ex.Message;
                shader = null;
            }

            Cache[cacheKey] = shader;
            return shader;
        }
    }

    private static byte[]? CompileBytecode(string hlsl, string profile)
    {
        byte[] source = Encoding.ASCII.GetBytes(hlsl);
        IntPtr code = IntPtr.Zero;
        IntPtr errors = IntPtr.Zero;
        try
        {
            int hr = D3DCompile(
                source,
                (IntPtr)source.Length,
                null,
                IntPtr.Zero,
                IntPtr.Zero,
                "main",
                profile,
                OptimizationLevel3,
                0,
                out code,
                out errors);

            if (errors != IntPtr.Zero)
                LastError = ReadBlobString(errors);
            else if (hr < 0)
                LastError = $"D3DCompile failed (0x{hr:X8})";

            if (hr < 0)
            {
                Debug.WriteLine($"[ShaderCompiler] {profile} compile failed: {LastError}");
                return null;
            }

            return code == IntPtr.Zero ? null : ReadBlobBytes(code);
        }
        finally
        {
            if (errors != IntPtr.Zero) ReleaseBlob(errors);
            if (code != IntPtr.Zero) ReleaseBlob(code);
        }
    }

    // ID3DBlob vtable: 0 QueryInterface, 1 AddRef, 2 Release, 3 GetBufferPointer, 4 GetBufferSize.
    private static IntPtr GetBlobFunction(IntPtr blob, int slot)
    {
        IntPtr vtable = Marshal.ReadIntPtr(blob);
        return Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
    }

    private static byte[] ReadBlobBytes(IntPtr blob)
    {
        var getPointer = Marshal.GetDelegateForFunctionPointer<GetBufferPointerDelegate>(GetBlobFunction(blob, 3));
        var getSize = Marshal.GetDelegateForFunctionPointer<GetBufferSizeDelegate>(GetBlobFunction(blob, 4));
        int size = checked((int)getSize(blob).ToUInt64());
        var bytes = new byte[size];
        if (size > 0) Marshal.Copy(getPointer(blob), bytes, 0, size);
        return bytes;
    }

    private static string ReadBlobString(IntPtr blob)
    {
        byte[] bytes = ReadBlobBytes(blob);
        int length = Array.IndexOf(bytes, (byte)0);
        return Encoding.ASCII.GetString(bytes, 0, length < 0 ? bytes.Length : length).Trim();
    }

    private static void ReleaseBlob(IntPtr blob)
    {
        var release = Marshal.GetDelegateForFunctionPointer<ReleaseDelegate>(GetBlobFunction(blob, 2));
        release(blob);
    }
}
