// Draws a 3D model on the graphics card: faces lit from the viewer and the sky, the edges between them, textures.
// Nothing is drawn while nothing moves.

using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Dilim.Engines.Models3D;
using Dilim.Engines.Preview;
using SkiaSharp;

namespace Dilim.App.Views.Preview;

/// <summary>Where the 3D view is looked at from. Angles in radians, lengths in the model's millimetres.</summary>
internal sealed class ModelCamera(GpuModel model)
{
    private const float FieldOfView = 0.66f; // 38°

    public float Yaw { get; private set; } = 0.62f;
    public float Pitch { get; private set; } = 0.42f;
    public Vector3 Target { get; private set; }
    public float Distance { get; private set; } = 1;

    /// <summary>A plan or an elevation: without perspective.</summary>
    public bool Flat { get; private set; }

    public Vector3 Forward => -Vector3.Normalize(new Vector3(MathF.Sin(Yaw) * MathF.Cos(Pitch), MathF.Sin(Pitch), MathF.Cos(Yaw) * MathF.Cos(Pitch)));
    private Vector3 Right => new(MathF.Cos(Yaw), 0, -MathF.Sin(Yaw));
    private Vector3 Up => Vector3.Cross(Right, Forward);

    /// <summary>The whole model from the front right, above.</summary>
    public void Fit(double width, double height) => Look(0.62f, 0.42f, false, width, height);

    public void Look(float yaw, float pitch, bool flat, double width, double height)
    {
        (Yaw, Pitch, Flat, Target) = (yaw, pitch, flat, Vector3.Zero);
        var up = MathF.Tan(FieldOfView / 2) * 0.9f;
        var aside = up * (float)Math.Max(0.1, width / Math.Max(1, height));
        var half = model.Size / 2;
        var distance = 0f;
        for (var corner = 0; corner < 8; corner++)
        {
            var p = new Vector3((corner & 1) == 0 ? -half.X : half.X, (corner & 2) == 0 ? -half.Y : half.Y, (corner & 4) == 0 ? -half.Z : half.Z);
            // In a flat view the size doesn't depend on the depth.
            var depth = flat ? 0 : Vector3.Dot(p, Forward);
            distance = MathF.Max(distance, MathF.Max(MathF.Abs(Vector3.Dot(p, Right)) / aside, MathF.Abs(Vector3.Dot(p, Up)) / up) - depth);
        }
        Distance = MathF.Max(distance, model.Radius * 0.01f);
    }

    public void Orbit(double dx, double dy)
    {
        Yaw -= (float)dx * 0.0085f;
        Pitch = Math.Clamp(Pitch + (float)dy * 0.0085f, -1.5707f, 1.5707f);
        Flat = false;
    }

    /// <summary>Moves the model with the pointer.</summary>
    public void Pan(double dx, double dy, double height)
    {
        var perUnit = 2 * Distance * MathF.Tan(FieldOfView / 2) / (float)Math.Max(1, height);
        Target += (Right * (float)-dx + Up * (float)dy) * perUnit;
    }

    /// <summary>Zooms; what is under the pointer stays there.</summary>
    public void Zoom(double factor, double x, double y, double width, double height)
    {
        var distance = Math.Clamp(Distance / (float)factor, model.Radius * 0.0008f, model.Radius * 40);
        var change = 1 - distance / Distance;
        var perUnit = 2 * Distance * MathF.Tan(FieldOfView / 2) / (float)Math.Max(1, height);
        Target += (Right * (float)(x - width / 2) - Up * (float)(y - height / 2)) * perUnit * change;
        Distance = distance;
    }

    public (Matrix4x4 View, Matrix4x4 Projection) Matrices(double width, double height)
    {
        var view = Matrix4x4.CreateLookAt(Target - Forward * Distance, Target, Up);
        // As near as the model allows: the depth buffer is exact close to the near plane only.
        var middle = Vector3.Dot(-(Target - Forward * Distance), Forward);
        var far = middle + model.Radius * 1.05f;
        var near = MathF.Max(middle - model.Radius * 1.05f, Distance * 0.004f);
        far = MathF.Max(far, near * 2);
        var aspect = (float)(width / Math.Max(1, height));
        var tan = MathF.Tan(FieldOfView / 2);
        var projection = new Matrix4x4();
        if (Flat)
        {
            near = middle - model.Radius * 1.05f;
            var half = Distance * tan;
            projection.M11 = 1 / (half * aspect);
            projection.M22 = 1 / half;
            projection.M33 = -2 / (far - near);
            projection.M43 = -(far + near) / (far - near);
            projection.M44 = 1;
        }
        else
        {
            projection.M11 = 1 / (tan * aspect);
            projection.M22 = 1 / tan;
            projection.M33 = (far + near) / (near - far);
            projection.M34 = -1;
            projection.M43 = 2 * far * near / (near - far);
        }
        return (view, projection);
    }
}

internal sealed class ModelView(GpuModel model) : OpenGlControlBase
{
    private const string VertexText = """
        layout(location = 0) in vec3 aPosition;
        layout(location = 1) in vec4 aNormal;
        layout(location = 2) in vec4 aColor;
        layout(location = 3) in vec2 aUv;
        uniform mat4 uView;
        uniform mat4 uProjection;
        out vec3 vPosition;
        out vec3 vNormal;
        out vec4 vColor;
        out vec2 vUv;
        void main() {
            vec4 p = uView * vec4(aPosition, 1.0);
            vPosition = p.xyz;
            vNormal = mat3(uView) * aNormal.xyz;
            vColor = aColor;
            vUv = vec2(aUv.x, 1.0 - aUv.y);
            gl_Position = uProjection * p;
        }
        """;

    // Faces without a direction of their own take the one of the surface. Both sides are lit: many files have faces that
    // point inwards. The sky makes roofs lighter than walls, so the shape stays readable from every side.
    private const string FaceText = """
        in vec3 vPosition;
        in vec3 vNormal;
        in vec4 vColor;
        in vec2 vUv;
        uniform mat4 uView;
        uniform sampler2D uTexture;
        uniform int uTextured;
        uniform int uFlat;
        out vec4 color;
        void main() {
            vec3 n = dot(vNormal, vNormal) < 0.01 ? cross(dFdx(vPosition), dFdy(vPosition)) : vNormal;
            n = normalize(n);
            vec3 eye = uFlat == 1 ? vec3(0.0, 0.0, 1.0) : normalize(-vPosition);
            if (dot(n, eye) < 0.0) n = -n;
            vec3 world = transpose(mat3(uView)) * n;
            float light = 0.46 + 0.20 * (0.5 + 0.5 * world.y) + 0.30 * max(dot(n, normalize(vec3(-0.45, 0.65, 0.75))), 0.0) + 0.10 * max(dot(n, eye), 0.0);
            vec4 c = vColor;
            if (uTextured == 1) {
                vec4 t = texture(uTexture, vUv);
                if (t.a < 0.35) discard;
                c.rgb *= t.rgb;
            }
            color = vec4(c.rgb * light, c.a);
        }
        """;

    private const string LineVertexText = """
        layout(location = 0) in vec3 aPosition;
        uniform mat4 uView;
        uniform mat4 uProjection;
        void main() { gl_Position = uProjection * (uView * vec4(aPosition, 1.0)); }
        """;

    private const string LineText = """
        uniform vec4 uColor;
        out vec4 color;
        void main() { color = uColor; }
        """;

    private const string CopyVertexText = """
        out vec2 vUv;
        void main() {
            vec2 p = vec2(gl_VertexID == 1 ? 3.0 : -1.0, gl_VertexID == 2 ? 3.0 : -1.0);
            vUv = p * 0.5 + 0.5;
            gl_Position = vec4(p, 0.0, 1.0);
        }
        """;

    private const string CopyText = """
        in vec2 vUv;
        uniform sampler2D uTexture;
        out vec4 color;
        void main() { color = texture(uTexture, vUv); }
        """;

    private readonly Dictionary<Texture3D, int> _textures = [];
    private Gl? _gl;
    private int _faces, _lines, _copy, _faceArray, _lineArray, _emptyArray;
    private readonly List<int> _buffers = [];
    private int _samples, _many, _manyColor, _manyDepth, _one, _oneColor;
    private PixelSize _size;

    public ModelCamera Camera { get; } = new(model);
    public bool ShowEdges { get; set; } = model.EdgesHelp;
    public Vector4 EdgeColor { get; set; } = new(0.11f, 0.12f, 0.14f, 0.9f);

    /// <summary>The graphics card took the model.</summary>
    public bool IsReady { get; private set; }

    /// <summary>It didn't: the message of the driver.</summary>
    public string? Problem { get; private set; }

    /// <summary>Raised when OpenGL initialization or framebuffer creation fails.</summary>
    public event Action? Failed;

    public void Refresh() => RequestNextFrameRendering();

    protected override void OnOpenGlInit(GlInterface gl)
    {
        base.OnOpenGlInit(gl);
        try
        {
            _gl = new Gl(gl);
            var head = GlVersion.Type == GlProfileType.OpenGLES
                ? "#version 300 es\nprecision highp float;\nprecision highp int;\nprecision highp sampler2D;\n"
                : "#version 330 core\n";
            _faces = _gl.Program(head + VertexText, head + FaceText);
            _lines = _gl.Program(head + LineVertexText, head + LineText);
            _copy = _gl.Program(head + CopyVertexText, head + CopyText);
            _gl.GenVertexArrays(1, out _emptyArray);

            _gl.GenVertexArrays(1, out _faceArray);
            _gl.BindVertexArray(_faceArray);
            _buffers.Add(_gl.Buffer(Gl.ArrayBuffer, model.Vertices, model.Vertices.Length * GpuVertex.Size));
            _gl.VertexAttribPointer(0, 3, Gl.Float, false, GpuVertex.Size, 0);
            _gl.VertexAttribPointer(1, 4, Gl.Byte, true, GpuVertex.Size, 12);
            _gl.VertexAttribPointer(2, 4, Gl.UnsignedByte, true, GpuVertex.Size, 16);
            _gl.VertexAttribPointer(3, 2, Gl.Float, false, GpuVertex.Size, 20);
            for (var i = 0; i < 4; i++)
                _gl.EnableVertexAttribArray(i);
            _buffers.Add(_gl.Buffer(Gl.ElementArrayBuffer, model.Indices, model.Indices.Length * 4));

            _gl.GenVertexArrays(1, out _lineArray);
            _gl.BindVertexArray(_lineArray);
            _buffers.Add(_gl.Buffer(Gl.ArrayBuffer, model.Edges, model.Edges.Length * 4));
            _gl.VertexAttribPointer(0, 3, Gl.Float, false, 12, 0);
            _gl.EnableVertexAttribArray(0);
            _gl.BindVertexArray(0);

            _gl.GetIntegerv(Gl.MaxSamples, out var most);
            _samples = Math.Clamp(most, 1, 4);
            foreach (var texture in model.Batches.Select(b => b.Texture).OfType<Texture3D>().Distinct())
                _textures[texture] = 0; // decoded in the background, the model shows without them first
            IsReady = true;
            _ = DecodeTexturesAsync();
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            Problem = ex.Message;
            _gl = null;
            Failed?.Invoke();
        }
    }

    private readonly Dictionary<Texture3D, (byte[] Pixels, int Width, int Height)> _decoded = [];

    private async Task DecodeTexturesAsync()
    {
        foreach (var texture in _textures.Keys.ToList())
        {
            var picture = await Task.Run(() => Decode(texture));
            if (_gl is null)
                return;
            if (picture is { } found)
                lock (_decoded)
                    _decoded[texture] = found;
            RequestNextFrameRendering();
        }
    }

    private static (byte[], int, int)? Decode(Texture3D texture)
    {
        const int Most = 2048;
        using var bitmap = SKBitmap.Decode(texture.Data);
        if (bitmap is null || bitmap.Width == 0 || bitmap.Height == 0)
            return null;
        var shrink = Math.Min(1, (double)Most / Math.Max(bitmap.Width, bitmap.Height));
        var info = new SKImageInfo(Math.Max(1, (int)(bitmap.Width * shrink)), Math.Max(1, (int)(bitmap.Height * shrink)), SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var target = new SKBitmap(info);
        if (!bitmap.ScalePixels(target, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)))
            return null;
        return (target.Bytes, info.Width, info.Height);
    }

    private void UploadTextures(Gl gl)
    {
        KeyValuePair<Texture3D, (byte[] Pixels, int Width, int Height)>[] pending;
        lock (_decoded)
        {
            if (_decoded.Count == 0)
                return;
            pending = [.. _decoded];
            _decoded.Clear();
        }
        foreach (var (texture, (pixels, width, height)) in pending)
        {
            gl.GenTextures(1, out var id);
            gl.BindTexture(Gl.Texture2D, id);
            var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            gl.TexImage2D(Gl.Texture2D, 0, Gl.Rgba8, width, height, 0, Gl.Rgba, Gl.UnsignedByte, pinned.AddrOfPinnedObject());
            pinned.Free();
            gl.GenerateMipmap(Gl.Texture2D);
            gl.TexParameteri(Gl.Texture2D, Gl.MinFilter, Gl.LinearMipmapLinear);
            gl.TexParameteri(Gl.Texture2D, Gl.MagFilter, Gl.Linear);
            gl.TexParameteri(Gl.Texture2D, Gl.WrapS, Gl.Repeat);
            gl.TexParameteri(Gl.Texture2D, Gl.WrapT, Gl.Repeat);
            _textures[texture] = id;
        }
    }

    protected override void OnOpenGlRender(GlInterface _, int fb)
    {
        if (_gl is not { } gl || Problem is not null)
            return;
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var size = new PixelSize(Math.Max(1, (int)(Bounds.Width * scaling)), Math.Max(1, (int)(Bounds.Height * scaling)));
        if (size != _size)
            Resize(gl, size);
        if (Problem is not null)
            return;
        UploadTextures(gl);

        gl.BindFramebuffer(Gl.Framebuffer, _many);
        gl.Viewport(0, 0, size.Width, size.Height);
        gl.Disable(Gl.ScissorTest);
        gl.Disable(Gl.CullFace);
        gl.Enable(Gl.DepthTest);
        gl.DepthFunc(Gl.LessOrEqual);
        gl.DepthMask(true);
        gl.ClearColor(0, 0, 0, 0);
        gl.Clear(Gl.ColorBufferBit | Gl.DepthBufferBit);
        gl.Enable(Gl.Blend);
        gl.BlendFuncSeparate(Gl.SrcAlpha, Gl.OneMinusSrcAlpha, Gl.One, Gl.OneMinusSrcAlpha);

        var (view, projection) = Camera.Matrices(size.Width, size.Height);
        var edges = ShowEdges && model.Edges.Length > 0;
        gl.UseProgram(_faces);
        Set(gl, _faces, view, projection);
        gl.Uniform1i(gl.GetUniformLocation(_faces, "uTexture"), 0);
        gl.Uniform1i(gl.GetUniformLocation(_faces, "uFlat"), Camera.Flat ? 1 : 0);
        var textured = gl.GetUniformLocation(_faces, "uTextured");
        // Faces a hair further away, so that the edges on them are seen.
        gl.Enable(Gl.PolygonOffsetFill);
        gl.PolygonOffset(1, 1);
        foreach (var batch in model.Batches)
        {
            if (batch.Transparent && edges)
                DrawEdges(gl, view, projection);
            if (batch.Transparent)
            {
                edges = false;
                gl.UseProgram(_faces);
                gl.DepthMask(false);
            }
            var texture = batch.Texture is { } t ? _textures.GetValueOrDefault(t) : 0;
            gl.Uniform1i(textured, texture == 0 ? 0 : 1);
            gl.ActiveTexture(Gl.Texture0);
            gl.BindTexture(Gl.Texture2D, texture);
            gl.BindVertexArray(_faceArray);
            gl.DrawElements(Gl.Triangles, batch.Count, Gl.UnsignedInt, (nint)batch.First * 4);
        }
        gl.Disable(Gl.PolygonOffsetFill);
        if (edges)
            DrawEdges(gl, view, projection);
        gl.DepthMask(true);

        // Several samples per pixel become one, then the picture goes to the window.
        gl.BindFramebuffer(Gl.ReadFramebuffer, _many);
        gl.BindFramebuffer(Gl.DrawFramebuffer, _one);
        gl.BlitFramebuffer(0, 0, size.Width, size.Height, 0, 0, size.Width, size.Height, Gl.ColorBufferBit, Gl.Nearest);
        gl.BindFramebuffer(Gl.Framebuffer, fb);
        gl.Disable(Gl.DepthTest);
        gl.Disable(Gl.Blend);
        gl.ClearColor(0, 0, 0, 0);
        gl.Clear(Gl.ColorBufferBit);
        gl.UseProgram(_copy);
        gl.Uniform1i(gl.GetUniformLocation(_copy, "uTexture"), 0);
        gl.ActiveTexture(Gl.Texture0);
        gl.BindTexture(Gl.Texture2D, _oneColor);
        gl.BindVertexArray(_emptyArray);
        gl.DrawArrays(Gl.Triangles, 0, 3);
        gl.BindVertexArray(0);
        gl.BindTexture(Gl.Texture2D, 0);
    }

    private void DrawEdges(Gl gl, Matrix4x4 view, Matrix4x4 projection)
    {
        gl.UseProgram(_lines);
        Set(gl, _lines, view, projection);
        gl.Uniform4f(gl.GetUniformLocation(_lines, "uColor"), EdgeColor.X, EdgeColor.Y, EdgeColor.Z, EdgeColor.W);
        gl.BindVertexArray(_lineArray);
        gl.DrawArrays(Gl.Lines, 0, model.Edges.Length / 3);
    }

    private static void Set(Gl gl, int program, Matrix4x4 view, Matrix4x4 projection)
    {
        gl.UniformMatrix4fv(gl.GetUniformLocation(program, "uView"), 1, false, Values(view));
        gl.UniformMatrix4fv(gl.GetUniformLocation(program, "uProjection"), 1, false, Values(projection));
    }

    private static float[] Values(Matrix4x4 m) => [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];

    private void Resize(Gl gl, PixelSize size)
    {
        FreeTargets(gl);
        _size = size;
        gl.GenFramebuffers(1, out _many);
        gl.BindFramebuffer(Gl.Framebuffer, _many);
        gl.GenRenderbuffers(1, out _manyColor);
        gl.BindRenderbuffer(Gl.Renderbuffer, _manyColor);
        gl.RenderbufferStorageMultisample(Gl.Renderbuffer, _samples, Gl.Rgba8, size.Width, size.Height);
        gl.FramebufferRenderbuffer(Gl.Framebuffer, Gl.ColorAttachment0, Gl.Renderbuffer, _manyColor);
        gl.GenRenderbuffers(1, out _manyDepth);
        gl.BindRenderbuffer(Gl.Renderbuffer, _manyDepth);
        gl.RenderbufferStorageMultisample(Gl.Renderbuffer, _samples, Gl.DepthComponent24, size.Width, size.Height);
        gl.FramebufferRenderbuffer(Gl.Framebuffer, Gl.DepthAttachment, Gl.Renderbuffer, _manyDepth);
        var manyOk = gl.CheckFramebufferStatus(Gl.Framebuffer) == Gl.FramebufferComplete;

        gl.GenFramebuffers(1, out _one);
        gl.BindFramebuffer(Gl.Framebuffer, _one);
        gl.GenTextures(1, out _oneColor);
        gl.BindTexture(Gl.Texture2D, _oneColor);
        gl.TexImage2D(Gl.Texture2D, 0, Gl.Rgba8, size.Width, size.Height, 0, Gl.Rgba, Gl.UnsignedByte, 0);
        gl.TexParameteri(Gl.Texture2D, Gl.MinFilter, Gl.Nearest);
        gl.TexParameteri(Gl.Texture2D, Gl.MagFilter, Gl.Nearest);
        gl.FramebufferTexture2D(Gl.Framebuffer, Gl.ColorAttachment0, Gl.Texture2D, _oneColor, 0);
        var oneOk = gl.CheckFramebufferStatus(Gl.Framebuffer) == Gl.FramebufferComplete;
        if (!manyOk || !oneOk)
        {
            Problem = "The graphics card refused the picture.";
            FreeTargets(gl);
            Failed?.Invoke();
        }
    }

    private void FreeTargets(Gl gl)
    {
        if (_size == default)
            return;
        gl.DeleteFramebuffers(1, ref _many);
        gl.DeleteFramebuffers(1, ref _one);
        gl.DeleteRenderbuffers(1, ref _manyColor);
        gl.DeleteRenderbuffers(1, ref _manyDepth);
        gl.DeleteTextures(1, ref _oneColor);
        _size = default;
    }

    protected override void OnOpenGlDeinit(GlInterface _)
    {
        base.OnOpenGlDeinit(_);
        if (_gl is not { } gl)
            return;
        FreeTargets(gl);
        foreach (var buffer in _buffers)
        {
            var id = buffer;
            gl.DeleteBuffers(1, ref id);
        }
        _buffers.Clear();
        foreach (var texture in _textures.Values.Where(t => t != 0))
        {
            var id = texture;
            gl.DeleteTextures(1, ref id);
        }
        _textures.Clear();
        lock (_decoded)
            _decoded.Clear();
        gl.DeleteVertexArrays(1, ref _faceArray);
        gl.DeleteVertexArrays(1, ref _lineArray);
        gl.DeleteVertexArrays(1, ref _emptyArray);
        gl.DeleteProgram(_faces);
        gl.DeleteProgram(_lines);
        gl.DeleteProgram(_copy);
        _gl = null;
        IsReady = false;
    }

    protected override void OnOpenGlLost()
    {
        base.OnOpenGlLost();
        // Everything on the card is gone already; the next start loads the model again.
        _buffers.Clear();
        _textures.Clear();
        lock (_decoded)
            _decoded.Clear();
        _size = default;
        _gl = null;
        Problem = null;
        IsReady = false;
    }
}
