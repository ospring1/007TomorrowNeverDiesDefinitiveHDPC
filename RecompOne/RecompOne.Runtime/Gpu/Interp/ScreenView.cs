namespace RecompOne.Runtime.Interp;

// The camera of a frame, for the screen-space interpolation: its rotation and projection (H, centre).
// A game patch calls Capture while the GTE holds the camera matrix (e.g. right before the world geometry
// is projected); the first capture after a frame is published belongs to the next frame.
public static class ScreenView
{
    internal static bool Pending;
    internal static readonly float[] Rotation = new float[9];
    internal static float H, Ofx, Ofy;
    internal static readonly float[] Translation = new float[3];

    // the transforms the scenery was projected with (the serial the GTE had when the game's terrain projector
    // ran): the last few, so a frame drawn two flips later still finds its own
    private static readonly int[] Scenery = new int[16];
    private static int _next;

    internal static bool IsScenery(int serial)
    {
        if (serial <= 0) return false;
        foreach (var s in Scenery) if (s == serial) return true;
        return false;
    }

    public static void Capture()
    {
        var serial = Gte.TransformSerial;
        if (serial > 0 && !IsScenery(serial)) Scenery[_next++ % Scenery.Length] = serial;
        if (Pending) return;
        Span<uint> rt = stackalloc uint[5];
        for (var i = 0; i < 5; i++) rt[i] = Gte.ReadControl(i);
        Rotation[0] = (short)rt[0] / 4096f;
        Rotation[1] = (short)(rt[0] >> 16) / 4096f;
        Rotation[2] = (short)rt[1] / 4096f;
        Rotation[3] = (short)(rt[1] >> 16) / 4096f;
        Rotation[4] = (short)rt[2] / 4096f;
        Rotation[5] = (short)(rt[2] >> 16) / 4096f;
        Rotation[6] = (short)rt[3] / 4096f;
        Rotation[7] = (short)(rt[3] >> 16) / 4096f;
        Rotation[8] = (short)rt[4] / 4096f;
        for (var i = 0; i < 3; i++) Translation[i] = (int)Gte.ReadControl(5 + i);
        H = Gte.ProjectionH;
        Ofx = (int)Gte.ReadControl(24) / 65536f;
        Ofy = (int)Gte.ReadControl(25) / 65536f;
        Pending = H > 0;
    }
}
