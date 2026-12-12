using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Three colors used by the signed turbidity control at -1, 0, and +1.
    /// </summary>
    [CreateAssetMenu(menuName = "OceanViz/Procedural Location/Turbidity Palette")]
    public sealed class TurbidityPalette : ScriptableObject
    {
        public string identifier;
        public string displayName;
        public Color colorAtMinusOne;
        public Color colorAtZero;
        public Color colorAtOne;
    }
}
