using System;
using Potato;
using UnityEngine;

internal sealed partial class VirtualFixture
{
    // A mask may rest only where it cannot touch a pixel of anything that tests masks.
    private static void MaskBoxes()
    {
        var r = new System.Random(11);
        float Next(double from, double to) => (float)(from + r.NextDouble() * (to - from));
        Vector2 Pair(double size) => new(Next(-size, size), Next(-size, size));
        int met = 0, shared = 0;
        var corners = new (double x, double y)[2, 4];
        var boxes = new DecoStore.MaskBox[2];
        var quad = new Vector3[4];
        for (int i = 0; i < 60000; i++)
        {
            for (int k = 0; k < 2; k++)
            {
                Vector2 world = Pair(8), scale = Pair(4), shift = Pair(2), half = new(Next(0, 3), Next(0, 3));
                float angle = Next(-900, 900);
                boxes[k].Cover(world, scale, angle, shift, half);
                DecoStore.MaskCorners(world, scale, angle, shift, new DecoBatch.Quad { A = -half, B = new(-half.x, half.y), C = half, D = new(half.x, -half.y) }, quad, 0);
                double cos = Math.Cos(angle * Math.PI / 180), sin = Math.Sin(angle * Math.PI / 180);
                double left = 1e9, right = -1e9, low = 1e9, high = -1e9;
                for (int c = 0; c < 4; c++)
                {
                    double x = scale.x * (double)(shift.x + (c is 0 or 1 ? -half.x : half.x)), y = scale.y * (double)(shift.y + (c is 0 or 3 ? -half.y : half.y));
                    var p = corners[k, c] = (world.x + cos * x - sin * y, world.y + sin * x + cos * y);
                    Check(Math.Abs(quad[c].x - p.Item1) < .001 && Math.Abs(quad[c].y - p.Item2) < .001, "Merged mask corner " + i);
                    (left, right, low, high) = (Math.Min(left, p.x), Math.Max(right, p.x), Math.Min(low, p.y), Math.Max(high, p.y));
                }
                Check(Math.Abs(boxes[k].Min.x - left) < .001 && Math.Abs(boxes[k].Max.x - right) < .001 &&
                    Math.Abs(boxes[k].Min.y - low) < .001 && Math.Abs(boxes[k].Max.y - high) < .001, "Mask box " + i);
            }
            bool meets = boxes[0].Meets(boxes[1], .01f);
            Check(meets == boxes[1].Meets(boxes[0], .01f), "Mask box order " + i);
            if (meets) met++;
            for (int n = 0; n < 6; n++)
            {
                // A point of the first image that also lies in the second.
                double u = r.NextDouble(), v = r.NextDouble();
                double x = corners[0, 0].x + u * (corners[0, 3].x - corners[0, 0].x) + v * (corners[0, 1].x - corners[0, 0].x);
                double y = corners[0, 0].y + u * (corners[0, 3].y - corners[0, 0].y) + v * (corners[0, 1].y - corners[0, 0].y);
                int side = 0;
                for (int c = 0; c < 4; c++)
                {
                    var (ax, ay) = corners[1, c];
                    var (bx, by) = corners[1, (c + 1) & 3];
                    side += (bx - ax) * (y - ay) - (by - ay) * (x - ax) >= 0 ? 1 : -1;
                }
                if (side is not (4 or -4)) continue;
                shared++;
                Check(meets, "Mask box misses a shared point " + i);
            }
        }
        Check(shared > 20000 && met < 50000, $"Mask box samples {shared} {met}");

        static DecoStore.MaskBox At(int back, int backOrder, int front, int frontOrder) => new()
        {
            Back = DecoStore.MaskBox.Place(back, backOrder), Front = DecoStore.MaskBox.Place(front, frontOrder)
        };
        // Layer values may be negative, and the order counts within a layer only.
        var range = At(-1, 32767, 0, -5);
        Check(range.Meets(At(-1, 32767, -1, 32767), 0) && range.Meets(At(0, -32768, 0, -32768), 0) && range.Meets(At(0, -5, 0, -5), 0) &&
            !range.Meets(At(-1, 32766, -1, 32766), 0) && !range.Meets(At(0, -4, 0, -4), 0) && !range.Meets(At(1, -32768, 1, -32768), 0), "Mask range");
        var all = new DecoStore.MaskBox();
        all.Everywhere();
        all.Back = long.MinValue;
        all.Front = long.MaxValue;
        var broken = At(0, 0, 0, 0);
        broken.Min = broken.Max = new Vector2(float.NaN, float.NaN);
        Check(all.Meets(range, 0) && range.Meets(all, 0) && all.Meets(broken, 0) && broken.Meets(all, 0) && broken.Meets(At(0, 0, 0, 0), 0), "Mask without limits");
    }
}
