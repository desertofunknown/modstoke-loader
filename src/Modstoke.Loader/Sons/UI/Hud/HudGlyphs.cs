// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Threading.Tasks;
using UnityEngine;
using Object = UnityEngine.Object;
using Point = System.Numerics.Vector2;

namespace Modstoke.Loader
{
    /// <summary>
    /// The marks a status badge carries, drawn by the Loader in one weight and size so every mod's badges read as one set
    /// beside the game's own vitals icons. Solid shapes, as the game's are: they read at a glance and in a pale world.
    /// </summary>
    public enum StatusGlyph : byte
    {
        /// <summary>A plain dot, for a state with no mark of its own.</summary>
        Dot,
        /// <summary>An exclamation mark.</summary>
        Alert,
        /// <summary>A crescent moon, as the game's own rest icon: night, rest.</summary>
        Moon,
        /// <summary>Two Zs: tiredness, sleep debt.</summary>
        Sleep,
        /// <summary>A lightning bolt: a stimulant, a rush.</summary>
        Bolt,
        /// <summary>A hollow drop: wet.</summary>
        Wet,
        /// <summary>A solid drop with a highlight: bleeding.</summary>
        Blood,
        Snowflake,
        Flame,
        /// <summary>A germ: illness.</summary>
        Germ,
        /// <summary>An apple: diet and food.</summary>
        Apple,
        /// <summary>A bone: a break or a sprain.</summary>
        Bone,
        /// <summary>A split capsule: medicine.</summary>
        Pill,
        Plus,
        /// <summary>A four-pointed sparkle: a perk or an effect.</summary>
        Star,
        /// <summary>An open eye: seen, in the open.</summary>
        EyeOpen,
        /// <summary>A half-lidded eye: partly seen.</summary>
        EyeHalf,
        /// <summary>A closed eye: hidden.</summary>
        EyeClosed,
        /// <summary>A drumstick, as the game's own fullness icon: food, hunger.</summary>
        Meat
    }

    /// <summary>
    /// The status badges' art for other displays of the same states, such as a watch face: each glyph, the dark disc under
    /// it, the ring round it and the colour of each tone, so every display reads as one set.
    /// </summary>
    /// <remarks>Game thread only. The pieces are white with their shape in the alpha; tint them with an image's colour.</remarks>
    public static class StatusArt
    {
        private static readonly Sprite[] Sprites = new Sprite[(int)StatusGlyph.Meat + 1];

        /// <summary>The glyph as a sprite, drawn the first time it is asked for.</summary>
        public static Sprite Glyph(StatusGlyph glyph)
        {
            var index = (int)glyph;
            if (index < 0 || index >= Sprites.Length) index = 0;
            var sprite = Sprites[index];
            if (sprite != null && sprite) return sprite;
            var texture = HudGlyphs.Glyph(glyph);
            return Sprites[index] = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect);
        }

        public static Sprite Disc => HudGlyphs.Disc;

        /// <summary>The badge's ring, which fills as a meter with a radial filled image.</summary>
        public static Sprite Ring => HudGlyphs.Ring;

        /// <summary>The tone's colour on the HUD: the game's vitals teal for Quiet, then green, amber and red.</summary>
        public static Color Tone(StatusTone tone) => tone switch
        {
            StatusTone.Good => StatusBadges.Green,
            StatusTone.Warning => StatusBadges.Amber,
            StatusTone.Urgent => StatusBadges.Red,
            _ => StatusBadges.Teal
        };
    }

    /// <summary>
    /// The badge's pieces, drawn once into small textures: each glyph, the dark disc under it and the ring around it, which
    /// also fills as a meter. Signed distances, antialiased over about a pixel, worked out on a worker and uploaded the
    /// first time each is needed; Unity's own math and pixel writes would be a native call each.
    /// </summary>
    internal static class HudGlyphs
    {
        internal const int Side = 128;
        // The ring's stroke against the disc, as the game's vitals icons draw theirs: about a seventh of the radius.
        internal const float RingOuter = 62f, RingInner = 50.5f;
        private const float Edge = 1.2f;
        private static readonly int Count = (int)StatusGlyph.Meat + 1;
        private static readonly Texture2D[] Glyphs = new Texture2D[Count];
        private static Texture2D _disc, _ring;
        private static Sprite _discSprite, _ringSprite;
        private static Task<byte[][]> _drawing;

        /// <summary>Starts drawing every piece on a worker, as while a loading screen covers the world.</summary>
        internal static void Warm() => _drawing ??= Task.Run(DrawAll);

        internal static Texture2D Glyph(StatusGlyph glyph)
        {
            var index = (int)glyph;
            if (index < 0 || index >= Count) index = 0;
            return Live(Glyphs[index]) ?? (Glyphs[index] = Upload(Pixels(index)));
        }

        internal static Sprite Disc => Live(_discSprite) ?? (_discSprite = SpriteOf(_disc = Live(_disc) ?? Upload(Pixels(Count))));

        internal static Sprite Ring => Live(_ringSprite) ?? (_ringSprite = SpriteOf(_ring = Live(_ring) ?? Upload(Pixels(Count + 1))));

        // A finished worker's pixels, or this one piece drawn now when the worker hasn't got that far.
        private static byte[] Pixels(int index)
        {
            var drawing = _drawing;
            if (drawing is { IsCompletedSuccessfully: true }) return drawing.Result[index];
            return Draw(index);
        }

        private static byte[][] DrawAll()
        {
            var drawn = new byte[Count + 2][];
            for (var i = 0; i < drawn.Length; i++) drawn[i] = Draw(i);
            return drawn;
        }

        private static byte[] Draw(int index)
        {
            Func<Point, float> shape = index switch
            {
                _ when index == Count => p => p.Length() - RingOuter,
                _ when index == Count + 1 => p => MathF.Abs(p.Length() - (RingOuter + RingInner) / 2f) - (RingOuter - RingInner) / 2f,
                _ => Shape((StatusGlyph)index)
            };
            var alpha = new byte[Side * Side];
            for (var y = 0; y < Side; y++)
                for (var x = 0; x < Side; x++)
                {
                    var d = shape(new Point(x + 0.5f - Side / 2f, y + 0.5f - Side / 2f));
                    alpha[y * Side + x] = (byte)MathF.Round(Math.Clamp(0.5f - d / Edge, 0f, 1f) * 255f);
                }
            return alpha;
        }

        // Each glyph in a box of about a hundred pixels about the centre, y up.
        private static Func<Point, float> Shape(StatusGlyph glyph) => glyph switch
        {
            StatusGlyph.Alert => p => MathF.Min(Segment(p, new(0, -2), new(0, 44)) - 10f, Circle(p, new(0, -38), 11f)),
            StatusGlyph.Moon => p => MathF.Max(Circle(p, new(-6, 0), 44f), -Circle(p, new(18, 16), 37f)),
            StatusGlyph.Sleep => Sleep,
            StatusGlyph.Bolt => p => Polygon(p, Bolt),
            StatusGlyph.Wet => p => MathF.Abs(Tear(p, new(0, -16), 31f, new(0, 54))) - 5.5f,
            StatusGlyph.Blood => p => MathF.Max(Tear(p, new(0, -16), 31f, new(0, 54)), -(Segment(p, new(-15, -26), new(-17, -8)) - 4.5f)),
            StatusGlyph.Snowflake => Snowflake,
            StatusGlyph.Flame => Flame,
            StatusGlyph.Germ => Germ,
            StatusGlyph.Apple => Apple,
            StatusGlyph.Bone => Bone,
            StatusGlyph.Pill => p => MathF.Max(Segment(p, -26f * Diagonal, 26f * Diagonal) - 20f, -(MathF.Abs(Point.Dot(p, Diagonal)) - 3f)),
            StatusGlyph.Plus => p => MathF.Min(Segment(p, new(-38, 0), new(38, 0)), Segment(p, new(0, -38), new(0, 38))) - 11f,
            StatusGlyph.Star => p => Polygon(p, Sparkle),
            StatusGlyph.EyeOpen => p => MathF.Min(MathF.Abs(Almond(p)) - 5f, p.Length() - 17f),
            StatusGlyph.EyeHalf => EyeHalf,
            StatusGlyph.Meat => Meat,
            StatusGlyph.EyeClosed => EyeClosed,
            _ => p => p.Length() - 18f
        };

        private static readonly Point Diagonal = Point.Normalize(new Point(1, 1));
        private static readonly Point[] Bolt = { new(14, 54), new(-30, -4), new(-4, -4), new(-16, -54), new(30, 10), new(4, 10) };
        private static readonly Point[] Sparkle =
        {
            new(0, 52), new(10.5f, 10.5f), new(52, 0), new(10.5f, -10.5f), new(0, -52), new(-10.5f, -10.5f), new(-52, 0), new(-10.5f, 10.5f)
        };

        // Three strokes through the middle and a pair of short branches on each arm.
        private static float Snowflake(Point p)
        {
            var d = float.MaxValue;
            for (var k = 0; k < 6; k++)
            {
                var a = MathF.PI / 2f + k * MathF.PI / 3f;
                var arm = new Point(MathF.Cos(a), MathF.Sin(a));
                d = MathF.Min(d, Segment(p, Point.Zero, 46f * arm) - 5f);
                var fork = 27f * arm;
                foreach (var turn in new[] { 0.8f, -0.8f })
                {
                    var b = a + turn;
                    d = MathF.Min(d, Segment(p, fork, fork + 14f * new Point(MathF.Cos(b), MathF.Sin(b))) - 4.5f);
                }
            }
            return d;
        }

        // A large Z and a small one above it to the right.
        private static float Sleep(Point p)
        {
            var large = Zed(p, new(-44, 23), new(4, -41)) - 7f;
            var small = Zed(p, new(16, 41), new(44, 9)) - 5.5f;
            return MathF.Min(large, small);
        }

        private static float Zed(Point p, Point topLeft, Point bottomRight)
        {
            var topRight = new Point(bottomRight.X, topLeft.Y);
            var bottomLeft = new Point(topLeft.X, bottomRight.Y);
            return MathF.Min(Segment(p, topLeft, topRight), MathF.Min(Segment(p, topRight, bottomLeft), Segment(p, bottomLeft, bottomRight)));
        }

        // A tall tongue with a shorter one either side and a hollow core, so it never reads as a drop.
        private static float Flame(Point p)
        {
            var body = MathF.Min(Tear(p, new(0, -20), 27f, new(7, 54)),
                MathF.Min(Tear(p, new(-17, -24), 17f, new(-29, 20)), Tear(p, new(18, -26), 15f, new(30, 12))));
            return MathF.Max(body, -Tear(p, new(0, -30), 11f, new(-3, 2)));
        }

        // A heavy round body with seven short knobbed stalks and two pits: solid and odd enough not to read as the snowflake.
        private static float Germ(Point p)
        {
            var d = p.Length() - 31f;
            for (var k = 0; k < 7; k++)
            {
                var a = MathF.PI / 2f + k * 2f * MathF.PI / 7f;
                var at = new Point(MathF.Cos(a), MathF.Sin(a));
                d = MathF.Min(d, MathF.Min(Segment(p, 28f * at, 37f * at) - 5.5f, Circle(p, 41f * at, 9f)));
            }
            return MathF.Max(d, -MathF.Min(Circle(p, new(-8, 7), 6.5f), Circle(p, new(9, -8), 5f)));
        }

        // A rounded leg of meat to the upper left and its bone out to the lower right, ending in two knuckles.
        private static float Meat(Point p)
        {
            var meat = MathF.Min(Circle(p, new(-12, 14), 31f), Circle(p, new(4, -2), 22f));
            var bone = MathF.Min(Segment(p, new(8, -8), new(30, -30)) - 6.5f, MathF.Min(Circle(p, new(37, -27), 9.5f), Circle(p, new(27, -37), 9.5f)));
            return MathF.Min(meat, bone);
        }

        // Two lobes with a dip between them at the top, a stem and a leaf.
        private static float Apple(Point p)
        {
            var body = MathF.Min(Circle(p, new(-13, -12), 30f), Circle(p, new(13, -12), 30f));
            body = MathF.Max(body, -Circle(p, new(0, 22), 9f));
            var stem = Segment(p, new(0, 10), new(-4, 36)) - 4.5f;
            var leaf = MathF.Max(Circle(p, new(12, 44), 16f), Circle(p, new(28, 28), 16f));
            return MathF.Min(body, MathF.Min(stem, leaf));
        }

        private static float Bone(Point p)
        {
            var across = new Point(-Diagonal.Y, Diagonal.X);
            var a = -28f * Diagonal;
            var b = 28f * Diagonal;
            var d = Segment(p, a, b) - 9f;
            foreach (var side in new[] { 1f, -1f })
            {
                d = MathF.Min(d, Circle(p, a + 10f * side * across - 5f * Diagonal, 12f));
                d = MathF.Min(d, Circle(p, b + 10f * side * across + 5f * Diagonal, 12f));
            }
            return d;
        }

        // An almond where two discs overlap: the upper lid's circle sits below and the lower lid's above.
        private const float Lid = 65f, LidOffset = 39f;

        private static float Almond(Point p)
            => MathF.Max(Circle(p, new(0, -LidOffset), Lid), Circle(p, new(0, LidOffset), Lid));

        private static float EyeHalf(Point p)
        {
            const float line = 4f;
            var below = MathF.Max(MathF.Abs(Almond(p)) - 5f, p.Y - line);
            var lid = Segment(p, new(-48.5f, line), new(48.5f, line)) - 5f;
            return MathF.Min(MathF.Min(below, lid), MathF.Max(p.Length() - 17f, p.Y - line));
        }

        // The lower lid's curve with three lashes hanging from it.
        private static float EyeClosed(Point p)
        {
            var curve = MathF.Max(MathF.Abs(Circle(p, new(0, LidOffset), Lid)) - 5f, p.Y - 2f);
            var d = curve;
            foreach (var x in new[] { -28f, 0f, 28f })
            {
                var y = LidOffset - MathF.Sqrt(Lid * Lid - x * x);
                d = MathF.Min(d, Segment(p, new(x, y), new(x + x * 0.22f, y - 13f)) - 4f);
            }
            return d;
        }

        // A drop: a disc and the two lines from its tip that touch it.
        private static float Tear(Point p, Point centre, float radius, Point tip)
        {
            var toTip = tip - centre;
            var length = toTip.Length();
            var along = toTip / length;
            var across = new Point(-along.Y, along.X);
            var c = radius / length;
            var s = MathF.Sqrt(1f - c * c);
            var left = centre + radius * (c * along + s * across);
            var right = centre + radius * (c * along - s * across);
            return MathF.Min(Circle(p, centre, radius), Polygon(p, new[] { tip, left, right }));
        }

        private static float Circle(Point p, Point centre, float radius) => (p - centre).Length() - radius;

        private static float Segment(Point p, Point a, Point b)
        {
            var ab = b - a;
            var t = Math.Clamp(Point.Dot(p - a, ab) / ab.LengthSquared(), 0f, 1f);
            return (p - (a + ab * t)).Length();
        }

        // Signed distance to a simple polygon, convex or not (negative inside).
        private static float Polygon(Point p, Point[] v)
        {
            var d = Point.DistanceSquared(p, v[0]);
            var sign = 1f;
            for (int i = 0, j = v.Length - 1; i < v.Length; j = i, i++)
            {
                var e = v[j] - v[i];
                var w = p - v[i];
                var b = w - e * Math.Clamp(Point.Dot(w, e) / e.LengthSquared(), 0f, 1f);
                d = MathF.Min(d, b.LengthSquared());
                var up = p.Y >= v[i].Y;
                var down = p.Y < v[j].Y;
                var left = e.X * w.Y > e.Y * w.X;
                if (up && down && left || !up && !down && !left) sign = -sign;
            }
            return sign * MathF.Sqrt(d);
        }

        // White, with the shape in the alpha; a mip chain keeps it smooth at the size the HUD draws it.
        private static Texture2D Upload(byte[] alpha)
        {
            var colors = new Color32[alpha.Length];
            for (var i = 0; i < alpha.Length; i++) colors[i] = new Color32(255, 255, 255, alpha[i]);
            var texture = new Texture2D(Side, Side, TextureFormat.RGBA32, true)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Trilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.SetPixels32(colors);
            texture.Apply(true, true);
            return texture;
        }

        private static Sprite SpriteOf(Texture2D texture)
        {
            var sprite = Sprite.Create(texture, new Rect(0, 0, Side, Side), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect);
            sprite.hideFlags = HideFlags.HideAndDontSave;
            return sprite;
        }

        private static T Live<T>(T value) where T : Object => value != null && value ? value : null;
    }
}
