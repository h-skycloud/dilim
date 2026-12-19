// The OpenGL (ES 3) functions the 3D preview needs, looked up from the context Avalonia made.

using System.Runtime.InteropServices;
using Avalonia.OpenGL;

namespace Dilim.App.Views.Preview;

internal sealed class Gl
{
    public const int ArrayBuffer = 0x8892, ElementArrayBuffer = 0x8893, StaticDraw = 0x88E4, Float = 0x1406, Byte = 0x1400, UnsignedByte = 0x1401, UnsignedInt = 0x1405,
        Triangles = 4, Lines = 1, ColorBufferBit = 0x4000, DepthBufferBit = 0x100, DepthTest = 0x0B71, Blend = 0x0BE2, PolygonOffsetFill = 0x8037, CullFace = 0x0B44,
        SrcAlpha = 0x0302, OneMinusSrcAlpha = 0x0303, One = 1, LessOrEqual = 0x0203, VertexShader = 0x8B31, FragmentShader = 0x8B30, CompileStatus = 0x8B81, LinkStatus = 0x8B82,
        Texture2D = 0x0DE1, Texture0 = 0x84C0, Rgba = 0x1908, Rgba8 = 0x8058, MinFilter = 0x2801, MagFilter = 0x2800, WrapS = 0x2802, WrapT = 0x2803, Repeat = 0x2901, Linear = 0x2601,
        LinearMipmapLinear = 0x2703, Framebuffer = 0x8D40, ReadFramebuffer = 0x8CA8, DrawFramebuffer = 0x8CA9, Renderbuffer = 0x8D41, ColorAttachment0 = 0x8CE0, DepthAttachment = 0x8D00,
        DepthComponent24 = 0x81A6, FramebufferComplete = 0x8CD5, Nearest = 0x2600, MaxSamples = 0x8D57, ScissorTest = 0x0C11;

    public delegate void D1(int a);
    public delegate void D2(int a, int b);
    public delegate void D3(int a, int b, int c);
    public delegate void D4(int a, int b, int c, int d);
    public delegate void D5(int a, int b, int c, int d, int e);
    public delegate void Gen(int count, out int id);
    public delegate void Del(int count, ref int id);
    public delegate int Create(int kind);
    public delegate int CreateProgramCall();
    public delegate int Check(int target);
    public delegate void Data(int target, nint size, nint data, int usage);
    public delegate void Source(int shader, int count, ref nint text, ref int length);
    public delegate void Get(int id, int name, out int value);
    public delegate void GetInt(int name, out int value);
    public delegate void Log(int id, int size, out int length, nint text);
    public delegate int Location(int program, [MarshalAs(UnmanagedType.LPStr)] string name);
    public delegate void Attribute(int index, int size, int type, [MarshalAs(UnmanagedType.U1)] bool normalized, int stride, nint offset);
    public delegate void Matrix(int location, int count, [MarshalAs(UnmanagedType.U1)] bool transpose, [In] float[] value);
    public delegate void F1(int location, float x);
    public delegate void F3(int location, float x, float y, float z);
    public delegate void F4(int location, float x, float y, float z, float w);
    public delegate void Color(float r, float g, float b, float a);
    public delegate void Offset(float factor, float units);
    public delegate void Draw(int mode, int count, int type, nint offset);
    public delegate void Image(int target, int level, int inner, int width, int height, int border, int format, int type, nint pixels);
    public delegate void Blit(int x0, int y0, int x1, int y1, int u0, int v0, int u1, int v1, int mask, int filter);
    public delegate void Mask([MarshalAs(UnmanagedType.U1)] bool on);

    public readonly Gen GenBuffers, GenVertexArrays, GenTextures, GenFramebuffers, GenRenderbuffers;
    public readonly Del DeleteBuffers, DeleteVertexArrays, DeleteTextures, DeleteFramebuffers, DeleteRenderbuffers;
    public readonly D2 BindBuffer, BindTexture, BindFramebuffer, BindRenderbuffer, AttachShader, BlendFunc, Uniform1i;
    public readonly D1 BindVertexArray, EnableVertexAttribArray, UseProgram, CompileShader, LinkProgram, DeleteShader, DeleteProgram, Enable, Disable, Clear, DepthFunc, ActiveTexture, GenerateMipmap;
    public readonly D3 TexParameteri, DrawArrays;
    public readonly D4 Viewport, FramebufferRenderbuffer, BlendFuncSeparate;
    public readonly D5 RenderbufferStorageMultisample, FramebufferTexture2D;
    public readonly Create CreateShader;
    public readonly CreateProgramCall CreateProgram;
    public readonly Check CheckFramebufferStatus;
    public readonly Data BufferData;
    public readonly Source ShaderSource;
    public readonly Get GetShaderiv, GetProgramiv;
    public readonly GetInt GetIntegerv;
    public readonly Log GetShaderInfoLog, GetProgramInfoLog;
    public readonly Location GetUniformLocation, GetAttribLocation;
    public readonly Attribute VertexAttribPointer;
    public readonly Matrix UniformMatrix4fv;
    public readonly F1 Uniform1f;
    public readonly F3 Uniform3f;
    public readonly F4 Uniform4f;
    public readonly Color ClearColor;
    public readonly Offset PolygonOffset;
    public readonly Draw DrawElements;
    public readonly Image TexImage2D;
    public readonly Blit BlitFramebuffer;
    public readonly Mask DepthMask;

    /// <exception cref="NotSupportedException">The context lacks one of them (older than OpenGL ES 3).</exception>
    public Gl(GlInterface gl)
    {
        T Find<T>(string name) where T : Delegate
        {
            var address = gl.GetProcAddress(name);
            return address == 0 ? throw new NotSupportedException($"{name} is missing.") : Marshal.GetDelegateForFunctionPointer<T>(address);
        }
        GenBuffers = Find<Gen>("glGenBuffers");
        GenVertexArrays = Find<Gen>("glGenVertexArrays");
        GenTextures = Find<Gen>("glGenTextures");
        GenFramebuffers = Find<Gen>("glGenFramebuffers");
        GenRenderbuffers = Find<Gen>("glGenRenderbuffers");
        DeleteBuffers = Find<Del>("glDeleteBuffers");
        DeleteVertexArrays = Find<Del>("glDeleteVertexArrays");
        DeleteTextures = Find<Del>("glDeleteTextures");
        DeleteFramebuffers = Find<Del>("glDeleteFramebuffers");
        DeleteRenderbuffers = Find<Del>("glDeleteRenderbuffers");
        BindBuffer = Find<D2>("glBindBuffer");
        BindTexture = Find<D2>("glBindTexture");
        BindFramebuffer = Find<D2>("glBindFramebuffer");
        BindRenderbuffer = Find<D2>("glBindRenderbuffer");
        AttachShader = Find<D2>("glAttachShader");
        BlendFunc = Find<D2>("glBlendFunc");
        Uniform1i = Find<D2>("glUniform1i");
        BindVertexArray = Find<D1>("glBindVertexArray");
        EnableVertexAttribArray = Find<D1>("glEnableVertexAttribArray");
        UseProgram = Find<D1>("glUseProgram");
        CompileShader = Find<D1>("glCompileShader");
        LinkProgram = Find<D1>("glLinkProgram");
        DeleteShader = Find<D1>("glDeleteShader");
        DeleteProgram = Find<D1>("glDeleteProgram");
        Enable = Find<D1>("glEnable");
        Disable = Find<D1>("glDisable");
        Clear = Find<D1>("glClear");
        DepthFunc = Find<D1>("glDepthFunc");
        ActiveTexture = Find<D1>("glActiveTexture");
        GenerateMipmap = Find<D1>("glGenerateMipmap");
        TexParameteri = Find<D3>("glTexParameteri");
        DrawArrays = Find<D3>("glDrawArrays");
        Viewport = Find<D4>("glViewport");
        FramebufferRenderbuffer = Find<D4>("glFramebufferRenderbuffer");
        BlendFuncSeparate = Find<D4>("glBlendFuncSeparate");
        RenderbufferStorageMultisample = Find<D5>("glRenderbufferStorageMultisample");
        FramebufferTexture2D = Find<D5>("glFramebufferTexture2D");
        CreateShader = Find<Create>("glCreateShader");
        CreateProgram = Find<CreateProgramCall>("glCreateProgram");
        CheckFramebufferStatus = Find<Check>("glCheckFramebufferStatus");
        BufferData = Find<Data>("glBufferData");
        ShaderSource = Find<Source>("glShaderSource");
        GetShaderiv = Find<Get>("glGetShaderiv");
        GetProgramiv = Find<Get>("glGetProgramiv");
        GetIntegerv = Find<GetInt>("glGetIntegerv");
        GetShaderInfoLog = Find<Log>("glGetShaderInfoLog");
        GetProgramInfoLog = Find<Log>("glGetProgramInfoLog");
        GetUniformLocation = Find<Location>("glGetUniformLocation");
        GetAttribLocation = Find<Location>("glGetAttribLocation");
        VertexAttribPointer = Find<Attribute>("glVertexAttribPointer");
        UniformMatrix4fv = Find<Matrix>("glUniformMatrix4fv");
        Uniform1f = Find<F1>("glUniform1f");
        Uniform3f = Find<F3>("glUniform3f");
        Uniform4f = Find<F4>("glUniform4f");
        ClearColor = Find<Color>("glClearColor");
        PolygonOffset = Find<Offset>("glPolygonOffset");
        DrawElements = Find<Draw>("glDrawElements");
        TexImage2D = Find<Image>("glTexImage2D");
        BlitFramebuffer = Find<Blit>("glBlitFramebuffer");
        DepthMask = Find<Mask>("glDepthMask");
    }

    /// <summary>Compiles a vertex and a fragment shader into a program.</summary>
    /// <exception cref="InvalidOperationException">With the driver's message.</exception>
    public int Program(string vertex, string fragment)
    {
        var program = CreateProgram();
        foreach (var (kind, text) in new[] { (VertexShader, vertex), (FragmentShader, fragment) })
        {
            var shader = CreateShader(kind);
            var bytes = Marshal.StringToHGlobalAnsi(text);
            var length = text.Length;
            ShaderSource(shader, 1, ref bytes, ref length);
            Marshal.FreeHGlobal(bytes);
            CompileShader(shader);
            GetShaderiv(shader, CompileStatus, out var compiled);
            if (compiled == 0)
                throw new InvalidOperationException(Message(GetShaderInfoLog, shader));
            AttachShader(program, shader);
            DeleteShader(shader);
        }
        LinkProgram(program);
        GetProgramiv(program, LinkStatus, out var linked);
        return linked != 0 ? program : throw new InvalidOperationException(Message(GetProgramInfoLog, program));
    }

    private static string Message(Log log, int id)
    {
        var memory = Marshal.AllocHGlobal(4096);
        try
        {
            log(id, 4096, out var length, memory);
            return Marshal.PtrToStringAnsi(memory, Math.Clamp(length, 0, 4096));
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    /// <summary>A buffer with the contents of an array.</summary>
    public int Buffer<T>(int target, T[] data, int bytes) where T : struct
    {
        GenBuffers(1, out var buffer);
        BindBuffer(target, buffer);
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            BufferData(target, bytes, handle.AddrOfPinnedObject(), StaticDraw);
        }
        finally
        {
            handle.Free();
        }
        return buffer;
    }
}
