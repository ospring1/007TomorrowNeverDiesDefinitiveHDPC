using System.Numerics;

namespace RecompOne.Runtime.Interp;

// The camera's motion between two frames measured from the scenery itself: the same 3D points (camera space)
// in both frames give the rigid motion c_now = R * c_prev + t that explains most of them (Kabsch / Horn,
// re-fitted without the outliers: characters, moving objects). Needs no knowledge of which game transform
// is the camera.
internal sealed class RigidMotion
{
    public bool Valid { get; private set; }
    public Quaternion Rotation { get; private set; } = Quaternion.Identity;
    public Vector3 Translation { get; private set; }

    private readonly List<(Vector3 Prev, Vector3 Now)> _pairs = [];
    private readonly List<bool> _keep = [];

    public void Clear()
    {
        _pairs.Clear();
        Valid = false;
    }

    public void Add(Vector3 prev, Vector3 now) => _pairs.Add((prev, now));

    // a motion known exactly (from the game's own camera transforms)
    public void SetExact(Quaternion rotation, Vector3 translation)
    {
        Rotation = rotation;
        Translation = translation;
        Valid = true;
    }

    public int Count => _pairs.Count;

    public void Solve()
    {
        Valid = false;
        if (_pairs.Count < 12) return;
        _keep.Clear();
        for (var i = 0; i < _pairs.Count; i++) _keep.Add(true);

        var q = Quaternion.Identity;
        var t = Vector3.Zero;
        for (var pass = 0; pass < 4; pass++)
        {
            if (!Fit(out q, out t)) return;
            // keep the points this motion explains (within 1.5% of their depth, at least 6 units)
            var kept = 0;
            for (var i = 0; i < _pairs.Count; i++)
            {
                var (p, n) = _pairs[i];
                var err = Vector3.Distance(Vector3.Transform(p, q) + t, n);
                _keep[i] = err <= MathF.Max(6f, n.Z * 0.015f * (pass == 0 ? 4f : 1f));
                if (_keep[i]) kept++;
            }
            if (kept < 12) return;
        }
        Rotation = q;
        Translation = t;
        Valid = true;
    }

    public bool Explains(Vector3 prev, Vector3 now) =>
        Valid && Vector3.Distance(Vector3.Transform(prev, Rotation) + Translation, now) <= MathF.Max(6f, now.Z * 0.015f);

    // the camera's turn alone explains it (a point held by the camera, such as the sky dome)
    public bool ExplainsTurn(Vector3 prev, Vector3 now) =>
        Valid && Vector3.Distance(Vector3.Transform(prev, Rotation), now) <= MathF.Max(6f, now.Z * 0.015f);

    // Horn's quaternion method on the kept pairs
    private bool Fit(out Quaternion q, out Vector3 t)
    {
        q = Quaternion.Identity;
        t = Vector3.Zero;
        Vector3 cp = Vector3.Zero, cn = Vector3.Zero;
        var n = 0;
        for (var i = 0; i < _pairs.Count; i++)
        {
            if (!_keep[i]) continue;
            cp += _pairs[i].Prev;
            cn += _pairs[i].Now;
            n++;
        }
        if (n < 12) return false;
        cp /= n;
        cn /= n;
        double sxx = 0, sxy = 0, sxz = 0, syx = 0, syy = 0, syz = 0, szx = 0, szy = 0, szz = 0;
        for (var i = 0; i < _pairs.Count; i++)
        {
            if (!_keep[i]) continue;
            var a = _pairs[i].Prev - cp;
            var b = _pairs[i].Now - cn;
            sxx += a.X * b.X; sxy += a.X * b.Y; sxz += a.X * b.Z;
            syx += a.Y * b.X; syy += a.Y * b.Y; syz += a.Y * b.Z;
            szx += a.Z * b.X; szy += a.Z * b.Y; szz += a.Z * b.Z;
        }
        // the 4x4 symmetric matrix whose top eigenvector is the rotation
        var m = new double[4, 4]
        {
            { sxx + syy + szz, syz - szy, szx - sxz, sxy - syx },
            { syz - szy, sxx - syy - szz, sxy + syx, szx + sxz },
            { szx - sxz, sxy + syx, -sxx + syy - szz, syz + szy },
            { sxy - syx, szx + sxz, syz + szy, -sxx - syy + szz }
        };
        // power iteration with a shift keeps it positive definite
        var shift = Math.Abs(sxx) + Math.Abs(syy) + Math.Abs(szz) + Math.Abs(sxy) + Math.Abs(sxz) + Math.Abs(syx) +
                    Math.Abs(syz) + Math.Abs(szx) + Math.Abs(szy) + 1.0;
        double w = 1, x = 0, y = 0, z = 0;
        for (var it = 0; it < 64; it++)
        {
            var nw = (m[0, 0] + shift) * w + m[0, 1] * x + m[0, 2] * y + m[0, 3] * z;
            var nx = m[1, 0] * w + (m[1, 1] + shift) * x + m[1, 2] * y + m[1, 3] * z;
            var ny = m[2, 0] * w + m[2, 1] * x + (m[2, 2] + shift) * y + m[2, 3] * z;
            var nz = m[3, 0] * w + m[3, 1] * x + m[3, 2] * y + (m[3, 3] + shift) * z;
            var len = Math.Sqrt(nw * nw + nx * nx + ny * ny + nz * nz);
            if (len < 1e-12) return false;
            w = nw / len; x = nx / len; y = ny / len; z = nz / len;
        }
        q = Quaternion.Normalize(new Quaternion((float)x, (float)y, (float)z, (float)w));
        t = cn - Vector3.Transform(cp, q);
        return float.IsFinite(q.W) && float.IsFinite(t.X);
    }

    // a current camera-space point as seen by the camera at weight w (0: previous frame's camera, 1: current)
    public Vector3 AtWeight(Vector3 now, float weight)
    {
        // c_now = R c_prev + t  =>  c_prev = R^-1 (c_now - t); the camera at w: c_w = R_w c_prev + w t
        var inv = Quaternion.Conjugate(Rotation);
        var prev = Vector3.Transform(now - Translation, inv);
        var rw = Quaternion.Slerp(Quaternion.Identity, Rotation, weight);
        return Vector3.Transform(prev, rw) + Translation * weight;
    }

    // a direction (point at infinity) as seen at weight w: rotation only
    public Vector3 DirectionAtWeight(Vector3 now, float weight)
    {
        var prev = Vector3.Transform(now, Quaternion.Conjugate(Rotation));
        return Vector3.Transform(prev, Quaternion.Slerp(Quaternion.Identity, Rotation, weight));
    }
}
