using Silk.NET.OpenGL;

namespace RecompOne.Runtime.Hle;

// RECOMPONE_FRAME_DUMP=dir,startSeconds,count (diagnostics): every presented frame (all of them, at the full
// presentation rate) is copied from the GPU, downscaled to 640 wide, kept in memory and written as raw RGB
// files (fNNNNN.rgb, 640xH, plus size.txt) once `count` frames were taken. Starts `startSeconds` after a
// mission overlay loads.
internal static class FrameDump
{
    private static readonly string? Dir;
    private static readonly double Start;
    private static readonly int Count;
    private static readonly int Width;
    private static readonly List<byte[]> Frames = [];
    private static int _w, _h;
    private static uint _fbo, _tex;
    private static bool _done;

    static FrameDump()
    {
        var v = Environment.GetEnvironmentVariable("RECOMPONE_FRAME_DUMP");
        if (string.IsNullOrEmpty(v)) return;
        var p = v.Split(',');
        Dir = p[0];
        Start = p.Length > 1 && double.TryParse(p[1], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 20.0;
        Count = p.Length > 2 && int.TryParse(p[2], out var c) ? c : 480;
        Width = p.Length > 3 && int.TryParse(p[3], out var wd) ? wd : 640;
    }

    public static bool Active => Dir != null && !_done;

    public static unsafe void Capture(GL gl, uint srcFbo, int srcW, int srcH)
    {
        if (!Dispatch.Dispatcher.LastOverlayName.StartsWith("level", StringComparison.Ordinal)) return;
        if ((Environment.TickCount64 - Dispatch.Dispatcher.LastOverlayTicks) / 1000.0 < Start) return;
        if (srcW <= 0 || srcH <= 0) return;

        var w = Math.Min(Width, srcW);
        var h = Math.Max(1, srcH * w / srcW);
        if (_fbo == 0 || w != _w || h != _h)
        {
            _w = w;
            _h = h;
            if (_fbo == 0)
            {
                _fbo = gl.GenFramebuffer();
                _tex = gl.GenTexture();
            }
            gl.BindTexture(TextureTarget.Texture2D, _tex);
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)w, (uint)h, 0, PixelFormat.Rgba,
                PixelType.UnsignedByte, null);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                TextureTarget.Texture2D, _tex, 0);
        }

        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, srcFbo);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _fbo);
        gl.BlitFramebuffer(0, 0, srcW, srcH, 0, 0, w, h, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Linear);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _fbo);
        var data = new byte[w * h * 3];
        fixed (byte* ptr = data)
            gl.ReadPixels(0, 0, (uint)w, (uint)h, PixelFormat.Rgb, PixelType.UnsignedByte, ptr);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, srcFbo);
        Frames.Add(data);

        if (Frames.Count < Count) return;
        _done = true;
        Directory.CreateDirectory(Dir!);
        File.WriteAllText(Path.Combine(Dir!, "size.txt"), $"{w} {h}");
        for (var i = 0; i < Frames.Count; i++)
            File.WriteAllBytes(Path.Combine(Dir!, $"f{i:D5}.rgb"), Frames[i]);
        Console.WriteLine($"[framedump] {Frames.Count} frames written to {Dir}");
        Frames.Clear();
    }
}
