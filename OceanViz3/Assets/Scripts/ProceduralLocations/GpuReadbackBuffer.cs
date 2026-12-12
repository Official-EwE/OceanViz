using System;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace OceanViz3
{
    /// <summary>
    /// Owns GPU transfer storage beyond Unity's one-frame request-result lifetime.
    /// Completion status is captured in the callback before the request expires.
    /// Dispose completes this transfer before releasing storage; the source must outlive it.
    /// </summary>
    public sealed class GpuReadbackBuffer<T> : IDisposable where T : struct
    {
        private NativeArray<T> data;
        private AsyncGPUReadbackRequest request;
        private bool submitted;
        private bool disposed;
        public bool IsCompleted { get; private set; }
        public bool HasError { get; private set; }

        public NativeArray<T> Data
        {
            get
            {
                Debug.Assert(!disposed && IsCompleted && !HasError, "Read GPU data only after a successful transfer and before disposal.");
                if (disposed) throw new ObjectDisposedException(nameof(GpuReadbackBuffer<T>));
                if (!IsCompleted || HasError) throw new InvalidOperationException("The GPU transfer has not completed successfully.");
                return data;
            }
        }

        public GpuReadbackBuffer(RenderTexture source, int elementCount)
        {
            Debug.Assert(source != null && source.IsCreated() && elementCount > 0, "GPU readback requires a live texture and matching storage.");
            data = new NativeArray<T>(elementCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            try
            {
                request = AsyncGPUReadback.RequestIntoNativeArray(ref data, source, 0, OnCompleted);
                submitted = true;
            }
            catch
            {
                data.Dispose();
                throw;
            }
        }

        private void OnCompleted(AsyncGPUReadbackRequest completed)
        {
            HasError = completed.hasError;
            IsCompleted = true;
        }

        public void Dispose()
        {
            if (!disposed)
            {
                // Cancellation must not free the array or its source while GPU copying is pending.
                if (submitted && !request.done) request.WaitForCompletion();
                if (data.IsCreated) data.Dispose();
                disposed = true;
            }
        }
    }
}
