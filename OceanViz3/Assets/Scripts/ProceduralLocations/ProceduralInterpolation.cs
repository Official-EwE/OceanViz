using UnityEngine;

namespace OceanViz3
{
    /// <summary>Local monotone cubic Hermite interpolation; preserves grid nodes without segment overshoot.</summary>
    public static class ProceduralInterpolation
    {
        public static float Cubic(float previous, float start, float end, float next, float t)
        {
            float delta = end - start;
            float left = Tangent(start - previous, delta);
            float right = Tangent(delta, next - end);
            float t2 = t * t;
            float t3 = t2 * t;
            return (2 * t3 - 3 * t2 + 1) * start + (t3 - 2 * t2 + t) * left +
                (-2 * t3 + 3 * t2) * end + (t3 - t2) * right;
        }

        private static float Tangent(float a, float b)
        {
            if (a * b <= 0) return 0;
            return 2 * a * b / (a + b);
        }
    }
}
