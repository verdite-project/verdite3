using System.Numerics;

namespace Kf3.QuickSlots;

/// <summary>
/// An item drawn for its card, lit as the menu's preview lights it (func_80025BE8). A weapon
/// lies on the card's diagonal, large and framed on the end that names it: a blade's guard at
/// the bottom left with its point running off the top right, an axe's or a mace's head at the
/// top right. Anything else stands as it is, tipped toward the eye and turned to show the most
/// of it. Verdite2's poses.
/// </summary>
static class ItemPicture
{
    const int Weapons = 34;                          // ids 0 to 33
    // The axes, the mace, the flails and the rods, whose wide end is the head and not a guard.
    static bool IsHeaded(int item) => item is (>= 20 and <= 24) or (>= 29 and <= 33);

    // Swords whose blade is wider at the point's end than the guard is.
    static bool IsBroadBladed(int item) => item is 0 or 1 or 2 or 5 or 6 or 16;

    const float Tip = 28 * MathF.PI / 180, EdgeTurn = 17 * MathF.PI / 180;
    const float WeaponReach = 1.45f;                 // a weapon's length, in card diagonals
    const float FocusInset = 0.3f, AnchorShift = 0.05f;
    const float ItemFill = 0.96f;

    const int Samples = 2;                           // across and down a pixel
    const float SeeThroughOpacity = 0.5f;

    /// <summary>Model to picture: the turn's rows are right, down and away.</summary>
    readonly record struct Framing(Vector3 Right, Vector3 Down, Vector3 Away, float Scale, Vector2 At)
    {
        public Vector3 Turn(Vector3 v) => new(Vector3.Dot(Right, v), Vector3.Dot(Down, v), Vector3.Dot(Away, v));
        public Vector3 Place(Vector3 v) { var t = Turn(v); return new(t.X * Scale + At.X, t.Y * Scale + At.Y, t.Z); }
    }

    public static Picture Draw(ItemModel model, int item, Texels texels, int width, int height)
    {
        int w = width * Samples, h = height * Samples;
        var framing = item < Weapons ? FrameWeapon(model.Vertices, w, h, IsHeaded(item), IsBroadBladed(item)) : FrameItem(model.Vertices, w, h);
        var canvas = new Canvas(w, h);
        foreach (bool seeThrough in new[] { false, true })        // what is see-through goes over the rest
            foreach (var face in model.Faces)
                if (face.SeeThrough == seeThrough) DrawFace(canvas, model, face, framing, texels);
        return canvas.Shrink(Samples);
    }

    // ---- framing ------------------------------------------------------------------------------

    static Framing FrameItem(Vector3[] v, int w, int h)
    {
        Framing best = default;
        float most = -1;
        for (int i = 0; i < 32; i++)
        {
            float yaw = i * MathF.PI / 16;
            var right = new Vector3(MathF.Cos(yaw), 0, MathF.Sin(yaw));
            var away = new Vector3(-MathF.Sin(yaw), 0, MathF.Cos(yaw));
            // Tipped so its top comes toward the eye.
            var f = new Framing(right, Vector3.UnitY * MathF.Cos(Tip) - away * MathF.Sin(Tip),
                                Vector3.UnitY * MathF.Sin(Tip) + away * MathF.Cos(Tip), 1, default);
            var (low, high) = Extent(v, f);
            var size = Vector2.Max(high - low, Vector2.One);
            if (size.X * size.Y <= most) continue;
            most = size.X * size.Y;
            float scale = Math.Min(w / size.X, h / size.Y) * ItemFill;
            best = f with { Scale = scale, At = new Vector2(w, h) / 2 - (low + high) / 2 * scale };
        }
        return best;
    }

    static Framing FrameWeapon(Vector3[] v, int w, int h, bool headed, bool broadBladed)
    {
        // Stood on its length with the flat to the eye, then turned a little to show its edge.
        var (along, thick) = Axes(v);
        var across = Vector3.Cross(along, thick);
        var right = across * MathF.Cos(EdgeTurn) + thick * MathF.Sin(EdgeTurn);
        var away = thick * MathF.Cos(EdgeTurn) - across * MathF.Sin(EdgeTurn);

        // Rolled onto the diagonal, with the end that names it where that kind's goes.
        var card = new Vector2(w, h);
        float diagonal = card.Length();
        var up = new Vector2(w, -h) / diagonal;              // toward the top right
        bool headHigh = WideEndIsHigh(v, right, along) != broadBladed;
        float flip = headHigh == headed ? 1 : -1;
        // (0, -1), the stood model's top, goes to up; (1, 0) to its right-hand side.
        var side = new Vector2(-up.Y, up.X);
        var f = new Framing((right * side.X - along * up.X) * flip, (right * side.Y - along * up.Y) * flip, away, 1, default);

        float low = float.MaxValue, high = float.MinValue, left = float.MaxValue, rightmost = float.MinValue;
        foreach (var q in v)
        {
            var t = f.Turn(q);
            var p = new Vector2(t.X, t.Y);
            (low, high) = (Math.Min(low, Vector2.Dot(p, up)), Math.Max(high, Vector2.Dot(p, up)));
            (left, rightmost) = (Math.Min(left, Vector2.Dot(p, side)), Math.Max(rightmost, Vector2.Dot(p, side)));
        }
        float length = Math.Max(1, high - low), width = Math.Max(1, rightmost - left);
        float room = diagonal * Math.Min(w / (float)h, h / (float)w);
        float scale = Math.Min(WeaponReach * diagonal / length, room / width);

        var focus = up * (headed ? high - FocusInset * length : low + FocusInset * length) + side * (left + rightmost) / 2;
        return f with { Scale = scale, At = card / 2 + up * (headed ? 1 : -1) * AnchorShift * diagonal - focus * scale };
    }

    /// <summary>A weapon's length, as the line between its two farthest vertices, and the way
    /// across it in which it is thinnest: the models do not lie along their own axes.</summary>
    static (Vector3 Along, Vector3 Thick) Axes(Vector3[] v)
    {
        var along = Vector3.UnitY;
        float far = 0;
        for (int i = 0; i < v.Length; i++)
            for (int j = i + 1; j < v.Length; j++)
                if (Vector3.DistanceSquared(v[i], v[j]) is var d && d > far) (far, along) = (d, v[j] - v[i]);
        along = Vector3.Normalize(along);

        var middle = v.Aggregate(Vector3.Zero, (a, b) => a + b) / v.Length;
        var a = Vector3.Normalize(Vector3.Cross(along, MathF.Abs(along.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY));
        var b = Vector3.Cross(along, a);
        var thick = a;
        double least = double.MaxValue;
        for (int i = 0; i < 180; i++)
        {
            float turn = i * MathF.PI / 180;
            var way = a * MathF.Cos(turn) + b * MathF.Sin(turn);
            double spread = v.Sum(q => Math.Pow(Vector3.Dot(q - middle, way), 2));
            if (spread < least) (least, thick) = (spread, way);
        }
        return (along, thick);
    }

    /// <summary>Whether the wider of its two end fifths is the one at <c>-along</c>, the top when stood.</summary>
    static bool WideEndIsHigh(Vector3[] v, Vector3 right, Vector3 along)
    {
        float low = v.Min(q => Vector3.Dot(q, along)), high = v.Max(q => Vector3.Dot(q, along)), fifth = (high - low) / 5;
        float Width(Func<float, bool> within)
        {
            var x = v.Where(q => within(Vector3.Dot(q, along))).Select(q => Vector3.Dot(q, right)).ToArray();
            return x.Max() - x.Min();                         // each end has the vertex that is its tip
        }
        return Width(a => a <= low + fifth) > Width(a => a >= high - fifth);
    }

    static (Vector2 Low, Vector2 High) Extent(Vector3[] v, Framing f)
    {
        var (low, high) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        foreach (var q in v)
        {
            var t = f.Turn(q);
            (low, high) = (Vector2.Min(low, new(t.X, t.Y)), Vector2.Max(high, new(t.X, t.Y)));
        }
        return (low, high);
    }

    // ---- drawing --------------------------------------------------------------------------------

    /// <summary>The preview's three lights, its back light, and how strong the three are.</summary>
    static readonly Vector3[] Lights = [new(0.5f, 0.5f, -0.5f), new(0, 0, -0.5f), new(1, 0, -0.5f)];
    const float BackLight = 60 / 256f, LightStrength = 0.75f;

    static float Lit(Vector3 normal)
    {
        float sum = BackLight;
        foreach (var l in Lights) sum += Math.Max(0, Vector3.Dot(l, normal)) * LightStrength;
        return sum;
    }

    static void DrawFace(Canvas canvas, ItemModel model, ItemModel.Face face, Framing framing, Texels texels)
    {
        var at = face.Corners.Select(c => framing.Place(model.Vertices[c.Vertex])).ToArray();
        if ((at[1].X - at[0].X) * (at[2].Y - at[0].Y) - (at[2].X - at[0].X) * (at[1].Y - at[0].Y) <= 0) return;   // faces away
        var light = face.Corners.Select(c => Lit(framing.Turn(model.Normals[c.Normal] / 4096f))).ToArray();
        Triangle(0, 1, 2);
        if (at.Length == 4) Triangle(1, 3, 2);

        void Triangle(int a, int b, int c) => canvas.Fill(at[a], at[b], at[c], (wa, wb, wc) =>
        {
            float u = face.Corners[a].U * wa + face.Corners[b].U * wb + face.Corners[c].U * wc;
            float v = face.Corners[a].V * wa + face.Corners[b].V * wb + face.Corners[c].V * wc;
            ushort texel = texels.At(face.Page, face.Palette, (int)u, (int)v);
            if (texel == 0) return default;
            var (r, g, bl) = Texels.Colour(texel);
            float lit = light[a] * wa + light[b] * wb + light[c] * wc;
            bool blended = face.SeeThrough && (texel & 0x8000) != 0;
            return new Vector4(Math.Min(r * lit, 1), Math.Min(g * lit, 1), Math.Min(bl * lit, 1), blended ? SeeThroughOpacity : 1);
        });
    }

    /// <summary>Colours with their opacity multiplied in, and the depth of what is solid.</summary>
    sealed class Canvas(int width, int height)
    {
        readonly Vector4[] _colour = new Vector4[width * height];
        readonly float[] _depth = Enumerable.Repeat(float.MaxValue, width * height).ToArray();

        public void Fill(Vector3 a, Vector3 b, Vector3 c, Func<float, float, float, Vector4> shade)
        {
            float area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
            if (area == 0) return;
            int x0 = Math.Max(0, (int)Math.Min(a.X, Math.Min(b.X, c.X))), x1 = Math.Min(width - 1, (int)Math.Max(a.X, Math.Max(b.X, c.X)));
            int y0 = Math.Max(0, (int)Math.Min(a.Y, Math.Min(b.Y, c.Y))), y1 = Math.Min(height - 1, (int)Math.Max(a.Y, Math.Max(b.Y, c.Y)));
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    float px = x + 0.5f, py = y + 0.5f;
                    float wb = ((px - a.X) * (c.Y - a.Y) - (c.X - a.X) * (py - a.Y)) / area;
                    float wc = ((b.X - a.X) * (py - a.Y) - (px - a.X) * (b.Y - a.Y)) / area;
                    float wa = 1 - wb - wc;
                    if (wa < 0 || wb < 0 || wc < 0) continue;
                    int i = y * width + x;
                    float z = a.Z * wa + b.Z * wb + c.Z * wc;
                    if (z >= _depth[i]) continue;
                    var s = shade(wa, wb, wc);
                    if (s.W == 0) continue;
                    if (s.W == 1) _depth[i] = z;
                    _colour[i] = new Vector4(s.X * s.W, s.Y * s.W, s.Z * s.W, s.W) + _colour[i] * (1 - s.W);
                }
        }

        public Picture Shrink(int samples)
        {
            int w = width / samples, h = height / samples;
            var rgba = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    var sum = Vector4.Zero;
                    for (int j = 0; j < samples; j++)
                        for (int i = 0; i < samples; i++) sum += _colour[(y * samples + j) * width + x * samples + i];
                    if (sum.W == 0) continue;
                    int at = (y * w + x) * 4;
                    for (int k = 0; k < 3; k++) rgba[at + k] = (byte)Math.Clamp(sum[k] / sum.W * 255, 0, 255);
                    rgba[at + 3] = (byte)Math.Clamp(sum.W / (samples * samples) * 255, 0, 255);
                }
            return new Picture(w, h, rgba);
        }
    }
}
