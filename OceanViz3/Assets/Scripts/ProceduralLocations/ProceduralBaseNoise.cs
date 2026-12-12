using Unity.Mathematics;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Deterministic broad landform noise for synthetic base shapes. Each channel of one seed is an
    /// independent field, so a shape can vary several features (shoreline position, canyon path,
    /// undulation) without them lining up. Values are fractal simplex noise in roughly -1 to 1.
    /// </summary>
    public readonly struct ProceduralBaseNoise
    {
        private const int Octaves = 3;
        private readonly float2 offset;

        public ProceduralBaseNoise(int seed, int channel)
        {
            Unity.Mathematics.Random random = new Unity.Mathematics.Random(math.hash(new int2(seed, channel)) | 1u);
            offset = random.NextFloat2(-1000.0f, 1000.0f);
        }

        /// <summary>Samples a 2D field whose largest features are about one wavelength across.</summary>
        public float Sample(float worldX, float worldZ, float wavelengthMetres)
        {
            Debug.Assert(wavelengthMetres > 0.0f, "Base noise requires a positive wavelength.");
            float2 position = new float2(worldX, worldZ) / wavelengthMetres + offset;
            float sum = 0.0f;
            float amplitude = 1.0f;
            float totalAmplitude = 0.0f;
            for (int octave = 0; octave < Octaves; octave++)
            {
                sum += noise.snoise(position) * amplitude;
                totalAmplitude += amplitude;
                amplitude *= 0.5f;
                // Rotating each octave hides the simplex grid's axis alignment.
                position = new float2(position.x * 1.6f - position.y * 1.2f, position.x * 1.2f + position.y * 1.6f) + 13.7f;
            }
            return sum / totalAmplitude;
        }

        /// <summary>Samples a 1D field along one coordinate, for example a shoreline or canyon path.</summary>
        public float Sample(float coordinate, float wavelengthMetres)
        {
            return Sample(coordinate, 0.0f, wavelengthMetres);
        }
    }
}
