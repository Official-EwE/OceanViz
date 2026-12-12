using System;
using System.Collections;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>Marine entry point for shared finite sand/gravel/mud transport over permanent rock.</summary>
    public sealed class GpuMarineErosionProcessor
    {
        private readonly GpuLayeredSedimentProcessor processor;
        public bool Succeeded => processor.Succeeded;
        public static bool IsSupported => GpuLayeredSedimentProcessor.IsSupported;
        public GpuMarineErosionProcessor(ComputeShader shader) { processor = new GpuLayeredSedimentProcessor(shader); }
        public IEnumerator Process(ProceduralSubstrateData data, MarineErosionSettings settings, Action<float,string> progress)
        {
            return processor.Process(data, LayeredSedimentSettings.Create(data, settings), progress);
        }
    }
}
