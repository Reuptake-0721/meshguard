using System;
using System.IO;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MoJianGuan
{
    [Serializable]
    internal sealed class VisualScore
    {
        public int view;
        public float rgbSsim;
        public float silhouetteIou;
    }

    internal static class MeshGuardVisualDiff
    {
        private const int Size = MeshGuardCapture.Size;
        private const int Window = 8;
        private const double C1 = 6.5025;
        private const double C2 = 58.5225;

        internal static bool Visible(Color32 depthPixel) => depthPixel.a > 127;

        internal static void RequireVisible(VisualFrame frame)
        {
            foreach (var pixel in frame.depth)
                if (Visible(pixel)) return;
            throw new InvalidOperationException("离屏深度图为空，无法进行可信的视觉验收。");
        }

        internal static VisualScore Compare(VisualFrame before, VisualFrame after, int view)
        {
            int union = 0, intersection = 0, measuredWindows = 0;
            double sumSsim = 0;
            for (int y = 0; y < Size; y += Window)
            for (int x = 0; x < Size; x += Window)
            {
                int occupied = 0;
                double a = 0, b = 0, aa = 0, bb = 0, ab = 0;
                for (int dy = 0; dy < Window; dy++)
                for (int dx = 0; dx < Window; dx++)
                {
                    int index = (y + dy) * Size + x + dx;
                    bool left = Visible(before.depth[index]);
                    bool right = Visible(after.depth[index]);
                    if (left && right) intersection++;
                    if (left || right) occupied++;
                    double l = Luma(before.rgb[index]), r = Luma(after.rgb[index]);
                    a += l; b += r; aa += l * l; bb += r * r; ab += l * r;
                }
                if (occupied == 0) continue;
                union += occupied;
                const double n = Window * Window;
                double avgA = a / n, avgB = b / n;
                double varA = (aa - a * avgA) / (n - 1), varB = (bb - b * avgB) / (n - 1);
                double covariance = (ab - a * avgB) / (n - 1);
                sumSsim += ((2 * avgA * avgB + C1) * (2 * covariance + C2)) /
                    ((avgA * avgA + avgB * avgB + C1) * (varA + varB + C2));
                measuredWindows++;
            }
            if (union == 0) throw new InvalidOperationException("比较的两个视角均无模型像素。");
            return new VisualScore
            {
                view = view + 1, rgbSsim = (float)(sumSsim / measuredWindows),
                silhouetteIou = (float)intersection / union
            };
        }

        private static double Luma(Color32 pixel) => 0.2126 * pixel.r + 0.7152 * pixel.g + 0.0722 * pixel.b;

        internal static Color32[] Heat(VisualFrame before, VisualFrame after)
        {
            var pixels = new Color32[Size * Size];
            for (int i = 0; i < pixels.Length; i++)
            {
                bool left = Visible(before.depth[i]), right = Visible(after.depth[i]);
                if (left != right)
                {
                    pixels[i] = left ? new Color32(249, 72, 52, 255) : new Color32(39, 207, 255, 255);
                    continue;
                }
                var a = before.rgb[i];
                var b = after.rgb[i];
                int delta = Mathf.Max(Math.Abs(a.r - b.r), Math.Max(Math.Abs(a.g - b.g), Math.Abs(a.b - b.b)));
                int strength = Mathf.Min(255, 4 * delta);
                pixels[i] = left
                    ? new Color32((byte)Math.Max(27, strength), (byte)Math.Max(30, strength / 2), 32, 255)
                    : new Color32(18, 22, 29, 255);
            }
            return pixels;
        }

        internal static void WriteDiagnostic(string path, VisualFrame frame) =>
            WriteGrid(path, 2, frame.rgb, frame.normal, frame.depth, frame.wire);

        internal static void WriteComparison(string path, VisualFrame before, VisualFrame after) =>
            WriteGrid(path, 3, before.rgb, after.rgb, Heat(before, after), before.wire, after.wire, after.normal);

        internal static void WriteOrbit(string path, VisualFrame[] frames)
        {
            var shots = Array.ConvertAll(frames, frame => frame.rgb);
            WriteGrid(path, 4, shots);
        }

        private static void WriteGrid(string path, int columns, params Color32[][] images)
        {
            int rows = (images.Length + columns - 1) / columns;
            var texture = new Texture2D(Size * columns, Size * rows, TextureFormat.RGB24, false);
            try
            {
                for (int i = 0; i < images.Length; i++)
                    texture.SetPixels32((i % columns) * Size, (rows - 1 - i / columns) * Size,
                        Size, Size, images[i]);
                texture.Apply(false);
                File.WriteAllBytes(path, texture.EncodeToPNG());
            }
            finally { Object.DestroyImmediate(texture); }
        }
    }
}
