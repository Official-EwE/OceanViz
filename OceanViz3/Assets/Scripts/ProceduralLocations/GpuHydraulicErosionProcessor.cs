using System;
using System.Collections;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>Accelerated runoff shapes finite deposits and weathers exposed rock into accounted sediment.</summary>
    public sealed class GpuHydraulicErosionProcessor
    {
        private readonly GpuLayeredSedimentProcessor processor;
        public bool Succeeded => processor.Succeeded;
        /// <summary>Optional, for process recordings: see GpuLayeredSedimentProcessor.StepObserver.</summary>
        public Action<LayeredSedimentStep> StepObserver { get => processor.StepObserver; set => processor.StepObserver = value; }
        public GpuHydraulicErosionProcessor(ComputeShader shader) { processor = new GpuLayeredSedimentProcessor(shader); }
        public IEnumerator Process(ProceduralSubstrateData data, ProceduralLocationRequest request, Action<float,string> progress)
        {
            return processor.Process(data, LayeredSedimentSettings.CreateRunoff(data, request), progress);
        }
    }
}
