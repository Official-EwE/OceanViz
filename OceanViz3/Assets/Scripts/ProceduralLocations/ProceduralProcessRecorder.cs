using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace OceanViz3
{
    /// <summary>Watches the real generation stages of a procedural location; see ProceduralLocationGenerator.ProcessObserver.</summary>
    internal interface IProceduralProcessObserver
    {
        /// <summary>Runs once before the formation is sampled for real, with access to the same layers.</summary>
        IEnumerator ObserveFormation(ProceduralFormationAssembly assembly);

        /// <summary>Called after every runoff transport and settling step with the live GPU state.</summary>
        void ObserveTransport(LayeredSedimentStep step);
    }

    /// <summary>
    /// Builds the initial substrate (base, formation and assumed deposits) of a window centred on the location
    /// exactly as a generation does, at any formation assembly progress.
    /// </summary>
    internal sealed class ProceduralFormationAssembly
    {
        private readonly ProceduralTerrainHeightLayers layers;
        public ProceduralLocationRequest Request { get; }

        public ProceduralFormationAssembly(ProceduralTerrainHeightLayers layers, ProceduralLocationRequest request)
        {
            Debug.Assert(layers != null && request != null, "Formation assembly requires the generation's layers and request.");
            this.layers = layers;
            Request = request;
        }

        public ProceduralSubstrateData Compose(int resolution, float domainSizeMetres, float progress)
        {
            Debug.Assert(layers.FormationEnabled, "Formation assembly needs an enabled Procedural Formation.");
            ProceduralSubstrateData data = new ProceduralSubstrateData(resolution, domainSizeMetres);
            float[,] heights = new float[resolution, resolution];
            float[,] ridges = new float[resolution, resolution];
            layers.FormationAssemblyProgress = progress;
            try { ProceduralLocationGenerator.SampleBaseRows(data, layers, heights, ridges, 0, resolution); }
            finally { layers.FormationAssemblyProgress = 1.0f; }
            ProceduralLocationGenerator.InitializeRows(data, null, heights, 0, resolution);
            ProceduralLocationGenerator.InitialMaterialWriters writers =
                ProceduralLocationGenerator.CreateInitialMaterialWriters(data, Request, false);
            ProceduralLocationGenerator.ComposeInitialMaterialRows(data, layers, Request, heights, ridges, writers, 0, resolution);
            return data;
        }
    }

    /// <summary>
    /// Development tool that records how a procedural seabed is made, for update videos, one folder of numbered
    /// 2560 x 1440 PNG frames (60 fps) per pass: "base" (the real-world or synthetic base alone), "rock" (the
    /// seafloor-scan rock stamps rising into place), "material" (sediment landforms fading in), "runoff" (Runoff
    /// Erosion step by step), then any finished-terrain segments recorded with RecordFinishedTerrain. Generation passes
    /// are drawn in the Material Types colours over a window centred on the location, from a fixed or slowly orbiting camera
    /// at a fixed pitch and distance chosen to keep the whole window in frame; finished-terrain segments render the real
    /// terrain from the same camera path in whatever Terrain Preview display mode is selected. Use it in Play Mode with
    /// Terrain Preview open (which turns off water, haze and bloom): call Begin, then Generate with formation and runoff
    /// on and Marine Sediment off; after the generation, record the finished terrain and call End. Only the formation is re-sampled per frame, at increasing assembly progress; everything else is the
    /// generator's own state.
    /// </summary>
    public sealed class ProceduralProcessRecorder : MonoBehaviour, IProceduralProcessObserver
    {
        public const int FrameWidth = 2560;
        public const int FrameHeight = 1440;
        public const int FramesPerSecond = 60;
        private const float FieldOfView = 40.0f;
        // Share of the frame's half-width and half-height the terrain may fill at any orbit angle.
        private const float FrameFill = 0.94f;
        // Rock stamps and runoff deposits can rise above the base surface the framing is measured on.
        private const float FramingHeightAllowance = 0.15f;
        private const int BaseFrames = 240;
        private const int RockFrames = 480;
        private const int MaterialFrames = 240;
        private const int MaterialHoldFrames = 60;
        // Formation is re-sampled every second frame; stamps rise slowly enough for 30 updates per second.
        private const int FramesPerFormationSample = 2;
        // Settling moves less per step than transport, so only every fourth step becomes a frame.
        private const int SettlingStepsPerFrame = 4;
        private static readonly Color Backdrop = TerrainPreviewStage.Backdrop;

        private ProceduralLocationGenerator generator;
        private string outputDirectory;
        private float windowSizeMetres;
        private float orbitDistance;
        private float orbitPitch;
        private float orbitStartYaw;
        private float orbitDegreesPerSecond;
        private int recordingLayer;
        private int frameIndex;
        private bool targetHeightKnown;
        private float targetHeight;
        private Camera recordingCamera;
        private RenderTexture multisampledTarget;
        private RenderTexture resolvedTarget;
        private Texture2D frameReadback;
        private GameObject surfaceObject;
        private Mesh surfaceMesh;
        private Material surfaceMaterial;
        private Texture2D coverageTexture;
        private Texture2D metricsTexture;
        private Vector3[] vertices;
        private Color[] coverage;
        private Color[] metrics;
        private int resolution;
        private int sourceOffset;

        /// <summary>True from Begin until End.</summary>
        public bool IsRecording { get; private set; }
        /// <summary>True once the last runoff step has been recorded; finished-terrain segments can follow.</summary>
        public bool GenerationRecorded { get; private set; }

        /// <summary>
        /// Starts watching the next generation. The window is centred on the location; its size must be a
        /// whole number of simulation cells (the Terrain Preview shows ProceduralLocationGenerator.VisualTerrainSize).
        /// The camera orbits at the given pitch, starting at the yaw (0 degrees per second keeps it fixed); its distance
        /// is chosen from the base surface so the whole window stays in frame at every angle it passes.
        /// </summary>
        public void Begin(ProceduralLocationGenerator targetGenerator, string directory, float windowSize,
            float pitchDegrees, float startYawDegrees, float degreesPerSecond)
        {
            Debug.Assert(!IsRecording, "A process recording is already running.");
            Debug.Assert(targetGenerator != null && targetGenerator.ProcessObserver == null,
                "Process recording needs a generator that no one else is watching.");
            Debug.Assert(!string.IsNullOrEmpty(directory) && windowSize > 0.0f,
                "Process recording needs an output folder and a window size.");
            Debug.Assert(pitchDegrees > 0.0f && pitchDegrees < 90.0f, "The orbit must look down at the terrain.");
            generator = targetGenerator;
            outputDirectory = directory;
            windowSizeMetres = windowSize;
            orbitPitch = pitchDegrees;
            orbitStartYaw = startYawDegrees;
            orbitDegreesPerSecond = degreesPerSecond;
            frameIndex = 0;
            targetHeightKnown = false;
            GenerationRecorded = false;
            recordingLayer = FindUnusedLayer();
            CreateRenderingObjects();
            generator.ProcessObserver = this;
            IsRecording = true;
            Debug.Log("[ProceduralProcessRecorder] Recording the next generation to " + outputDirectory);
        }

        IEnumerator IProceduralProcessObserver.ObserveFormation(ProceduralFormationAssembly assembly)
        {
            Debug.Assert(IsRecording, "Formation frames need an active recording.");
            Debug.Assert(assembly.Request.hydraulicErosionStrength > 0.0f,
                "The recording shows runoff after formation, so Runoff Erosion must be on.");
            Debug.Assert(!assembly.Request.marineErosionEnabled,
                "The recording ends with runoff, so Marine Sediment must be off or it would change the terrain unseen.");
            MarineErosionSettings simulation = MarineErosionSettings.Create(assembly.Request,
                ProceduralLocationGenerator.SimulationTerrainSize);
            PrepareWindow(simulation.CellSizeMetres, simulation.Resolution, ProceduralLocationGenerator.SimulationTerrainSize);
            const float rockDone = AdvancedErosionTerrainDetail.RockStampsCompleteProgress;
            IEnumerator[] segments = {
                RecordAssembly(assembly, "base", BaseFrames, 0, 0.0f, 0.0f),
                RecordAssembly(assembly, "rock", RockFrames, 0, 0.0f, rockDone),
                RecordAssembly(assembly, "material", MaterialFrames, MaterialHoldFrames, rockDone, 1.0f) };
            foreach (IEnumerator segment in segments)
                while (segment.MoveNext()) yield return segment.Current;
            Debug.Log("[ProceduralProcessRecorder] Formation recorded up to frame " + frameIndex + ".");
        }

        private IEnumerator RecordAssembly(ProceduralFormationAssembly assembly, string segment, int frames, int holdFrames,
            float fromProgress, float toProgress)
        {
            string folder = SegmentFolder(segment);
            float lastProgress = -1.0f;
            for (int frame = 0; frame < frames + holdFrames; frame++)
            {
                float progress = Mathf.Lerp(fromProgress, toProgress, Mathf.Clamp01(frame / (float)(frames - 1)));
                bool sampleFrame = frame % FramesPerFormationSample == 0 || frame == frames - 1;
                if (progress != lastProgress && sampleFrame)
                {
                    ProceduralSubstrateData data = assembly.Compose(resolution, windowSizeMetres, progress);
                    for (int z = 0; z < resolution; z++)
                        for (int x = 0; x < resolution; x++)
                            SetCell(x, z, data.HeightAt(x, z), data.Materials.CoverageAt(x, z));
                    ApplySurface();
                    lastProgress = progress;
                }
                RenderFrame(folder, frame);
                yield return null;
            }
        }

        /// <summary>
        /// Records the finished terrain itself (not the recording surface) from the continuing camera path, in the
        /// Terrain Preview display mode the caller has selected. Run after the recorded generation has completed.
        /// </summary>
        public IEnumerator RecordFinishedTerrain(string segment, int frames)
        {
            Debug.Assert(IsRecording && GenerationRecorded, "Record the finished terrain after the recorded generation.");
            surfaceObject.SetActive(false);
            recordingCamera.cullingMask = ~(1 << recordingLayer) & ~(1 << LayerMask.NameToLayer("UI"));
            string folder = SegmentFolder(segment);
            for (int frame = 0; frame < frames; frame++)
            {
                RenderFrame(folder, frame);
                yield return null;
            }
        }

        /// <summary>Stops recording and releases the recording camera, surface and targets.</summary>
        public void End()
        {
            if (generator != null && ReferenceEquals(generator.ProcessObserver, this)) generator.ProcessObserver = null;
            IsRecording = false;
            Debug.Log("[ProceduralProcessRecorder] Recording ended: " + frameIndex + " frames in " + outputDirectory);
            DestroyRenderingObjects();
        }

        void IProceduralProcessObserver.ObserveTransport(LayeredSedimentStep step)
        {
            Debug.Assert(IsRecording, "Runoff frames need an active recording.");
            if (!step.Settings.Runoff) return;
            int stepsPerFrame = 1;
            if (step.Settling) stepsPerFrame = SettlingStepsPerFrame;
            bool lastStep = step.Settling && step.Step + 1 == step.Steps;
            if ((step.Step + 1) % stepsPerFrame != 0 && !lastStep) return;
            Debug.Assert(Mathf.Approximately(step.Settings.CellSize, windowSizeMetres / (resolution - 1)),
                "Runoff must run on the grid the window was prepared for.");
            AsyncGPUReadbackRequest bedRequest = AsyncGPUReadback.Request(step.Bed, 0, sourceOffset, resolution,
                sourceOffset, resolution, 0, ProceduralSedimentLayers.Count);
            AsyncGPUReadbackRequest rockRequest = AsyncGPUReadback.Request(step.Rock, 0, sourceOffset, resolution,
                sourceOffset, resolution, 0, 1);
            bedRequest.WaitForCompletion();
            rockRequest.WaitForCompletion();
            if (bedRequest.hasError || rockRequest.hasError)
                throw new InvalidOperationException("Process recording could not read the runoff state back from the GPU.");
            ProceduralSubstrateData window = new ProceduralSubstrateData(resolution, windowSizeMetres);
            NativeArray<float> rock = rockRequest.GetData<float>(0);
            for (int layer = 0; layer < ProceduralSedimentLayers.Count; layer++)
            {
                NativeArray<Color> bed = bedRequest.GetData<Color>(layer);
                for (int z = 0; z < resolution; z++)
                    for (int x = 0; x < resolution; x++) window.Sediments.Set(layer, x, z, bed[z * resolution + x]);
            }
            for (int z = 0; z < resolution; z++)
                for (int x = 0; x < resolution; x++)
                {
                    window.BedrockElevation[z, x] = rock[z * resolution + x];
                    SetCell(x, z, window.HeightAt(x, z), window.Sediments.SurfaceCoverage(x, z));
                }
            ApplySurface();
            string folder = SegmentFolder("runoff");
            RenderFrame(folder, CountFiles(folder));
            if (!lastStep) return;
            generator.ProcessObserver = null;
            GenerationRecorded = true;
            Debug.Log("[ProceduralProcessRecorder] Generation recorded up to frame " + frameIndex + ".");
        }

        private void PrepareWindow(float cellSize, int sourceResolution, float sourceDomainSize)
        {
            resolution = Mathf.RoundToInt(windowSizeMetres / cellSize) + 1;
            Debug.Assert(Mathf.Abs((resolution - 1) * cellSize - windowSizeMetres) < 0.001f,
                "The recording window must be a whole number of simulation cells.");
            sourceOffset = Mathf.RoundToInt((sourceDomainSize - windowSizeMetres) * 0.5f / cellSize);
            Debug.Assert(sourceOffset >= 0 && sourceOffset + resolution <= sourceResolution,
                "The recording window must lie inside the simulated domain.");
            int count = resolution * resolution;
            vertices = new Vector3[count];
            coverage = new Color[count];
            metrics = new Color[count];
            int[] triangles = new int[(resolution - 1) * (resolution - 1) * 6];
            int t = 0;
            for (int z = 0; z < resolution - 1; z++)
                for (int x = 0; x < resolution - 1; x++)
                {
                    int i = z * resolution + x;
                    triangles[t++] = i; triangles[t++] = i + resolution; triangles[t++] = i + 1;
                    triangles[t++] = i + 1; triangles[t++] = i + resolution; triangles[t++] = i + resolution + 1;
                }
            float minimum = -windowSizeMetres * 0.5f;
            for (int z = 0; z < resolution; z++)
                for (int x = 0; x < resolution; x++)
                    vertices[z * resolution + x] = new Vector3(minimum + x * cellSize, 0.0f, minimum + z * cellSize);
            surfaceMesh.Clear();
            surfaceMesh.indexFormat = IndexFormat.UInt32;
            surfaceMesh.vertices = vertices;
            surfaceMesh.triangles = triangles;
            coverageTexture = MakeTexture("Recording Coverage");
            metricsTexture = MakeTexture("Recording Metrics");
            surfaceMaterial.SetTexture("_MaterialMap", coverageTexture);
            surfaceMaterial.SetTexture("_TerrainMetrics", metricsTexture);
            surfaceMaterial.SetVector("_MapParameters", new Vector4(minimum, minimum, windowSizeMetres, resolution));
        }

        private void SetCell(int x, int z, float height, Color cellCoverage)
        {
            int index = z * resolution + x;
            vertices[index].y = height;
            coverage[index] = cellCoverage;
            metrics[index] = new Color(0.0f, 0.0f, 0.0f, height);
        }

        private void ApplySurface()
        {
            surfaceMesh.vertices = vertices;
            surfaceMesh.RecalculateBounds();
            coverageTexture.SetPixels(coverage);
            coverageTexture.Apply(false, false);
            metricsTexture.SetPixels(metrics);
            metricsTexture.Apply(false, false);
            if (targetHeightKnown) return;
            double sum = 0;
            float minimumHeight = float.PositiveInfinity;
            float maximumHeight = float.NegativeInfinity;
            foreach (Vector3 vertex in vertices)
            {
                sum += vertex.y;
                minimumHeight = Mathf.Min(minimumHeight, vertex.y);
                maximumHeight = Mathf.Max(maximumHeight, vertex.y);
            }
            targetHeight = (float)(sum / vertices.Length);
            float allowance = (maximumHeight - minimumHeight) * FramingHeightAllowance;
            FitOrbit(minimumHeight - allowance, maximumHeight + allowance);
            targetHeightKnown = true;
            Debug.Log("[ProceduralProcessRecorder] Orbit distance " + orbitDistance.ToString("F0") + " m for elevations " +
                minimumHeight.ToString("F1") + " to " + maximumHeight.ToString("F1") + " m.");
        }

        /// <summary>
        /// Chooses the smallest orbit distance, and a vertical lens shift, that keep the window's bounding box inside
        /// the frame at every yaw the camera will pass (only the start yaw for a camera that does not orbit). From a low pitch the near half of the terrain fills more of the view than the far
        /// half, so the shift centres the terrain vertically instead of the orbit target.
        /// </summary>
        private void FitOrbit(float minimumHeight, float maximumHeight)
        {
            float half = windowSizeMetres * 0.5f;
            float[] heights = { minimumHeight - targetHeight, maximumHeight - targetHeight };
            List<Vector3> corners = new List<Vector3>();
            float nearest = 0.0f;
            // A camera that does not orbit only needs to fit the terrain from its one view, so it can come closer.
            List<float> yaws = new List<float>();
            if (orbitDegreesPerSecond == 0.0f)
            {
                yaws.Add(orbitStartYaw);
            }
            else
            {
                for (int yaw = 0; yaw < 360; yaw += 5) yaws.Add(yaw);
            }
            foreach (float yaw in yaws)
            {
                Quaternion toCamera = Quaternion.Inverse(Quaternion.Euler(orbitPitch, yaw, 0.0f));
                foreach (float x in new[] { -half, half })
                    foreach (float y in heights)
                        foreach (float z in new[] { -half, half })
                        {
                            Vector3 local = toCamera * new Vector3(x, y, z);
                            corners.Add(local);
                            nearest = Mathf.Max(nearest, -local.z);
                        }
            }
            float tooClose = nearest + recordingCamera.nearClipPlane;
            float distance = tooClose + windowSizeMetres * 100.0f;
            Debug.Assert(FitsFrame(corners, distance, out _), "A distant enough camera must always fit the terrain.");
            for (int iteration = 0; iteration < 40; iteration++)
            {
                float middle = (tooClose + distance) * 0.5f;
                if (FitsFrame(corners, middle, out _)) distance = middle;
                else tooClose = middle;
            }
            FitsFrame(corners, distance, out float shift);
            orbitDistance = distance;
            Matrix4x4 projection = Matrix4x4.Perspective(FieldOfView, recordingCamera.aspect,
                recordingCamera.nearClipPlane, recordingCamera.farClipPlane);
            // Normalized device y = m11 * y / depth - m12, so this moves the whole image up by the shift.
            projection.m12 = -shift;
            recordingCamera.projectionMatrix = projection;
        }

        /// <summary>
        /// Whether the camera-relative corners, seen from the given orbit distance, fit the frame once shifted
        /// vertically by the returned amount (in normalized device units).
        /// </summary>
        private static bool FitsFrame(List<Vector3> corners, float distance, out float shift)
        {
            float verticalTangent = Mathf.Tan(FieldOfView * 0.5f * Mathf.Deg2Rad);
            float horizontalTangent = verticalTangent * FrameWidth / FrameHeight;
            float lowest = float.PositiveInfinity;
            float highest = float.NegativeInfinity;
            shift = 0.0f;
            foreach (Vector3 corner in corners)
            {
                float depth = corner.z + distance;
                if (Mathf.Abs(corner.x) / (depth * horizontalTangent) > FrameFill) return false;
                float y = corner.y / (depth * verticalTangent);
                lowest = Mathf.Min(lowest, y);
                highest = Mathf.Max(highest, y);
            }
            shift = -(lowest + highest) * 0.5f;
            return highest - lowest <= 2.0f * FrameFill;
        }

        private void RenderFrame(string folder, int index)
        {
            float yaw = orbitStartYaw + frameIndex * orbitDegreesPerSecond / FramesPerSecond;
            Quaternion rotation = Quaternion.Euler(orbitPitch, yaw, 0.0f);
            Vector3 target = new Vector3(0.0f, targetHeight, 0.0f);
            recordingCamera.transform.SetPositionAndRotation(target - rotation * Vector3.forward * orbitDistance, rotation);
            RenderPipeline.StandardRequest request = new RenderPipeline.StandardRequest { destination = multisampledTarget };
            Debug.Assert(RenderPipeline.SupportsRenderRequest(recordingCamera, request),
                "The render pipeline must support rendering the recording camera on request.");
            RenderPipeline.SubmitRenderRequest(recordingCamera, request);
            Graphics.Blit(multisampledTarget, resolvedTarget);
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = resolvedTarget;
            frameReadback.ReadPixels(new Rect(0, 0, FrameWidth, FrameHeight), 0, 0, false);
            frameReadback.Apply(false, false);
            RenderTexture.active = previous;
            File.WriteAllBytes(Path.Combine(folder, "frame_" + index.ToString("00000") + ".png"), frameReadback.EncodeToPNG());
            frameIndex++;
        }

        private void CreateRenderingObjects()
        {
            Shader shader = Resources.Load<Shader>("Shaders/ProceduralMaterialTypes");
            Debug.Assert(shader != null, "Process recording draws with the Material Types preview shader.");
            surfaceMaterial = new Material(shader) { name = "Process Recording Material Types" };
            surfaceMesh = new Mesh { name = "Process Recording Surface" };
            surfaceObject = new GameObject("Process Recording Surface");
            surfaceObject.layer = recordingLayer;
            surfaceObject.transform.SetParent(transform, false);
            surfaceObject.AddComponent<MeshFilter>().sharedMesh = surfaceMesh;
            MeshRenderer meshRenderer = surfaceObject.AddComponent<MeshRenderer>();
            meshRenderer.sharedMaterial = surfaceMaterial;
            meshRenderer.shadowCastingMode = ShadowCastingMode.Off;
            meshRenderer.receiveShadows = false;

            GameObject cameraObject = new GameObject("Process Recording Camera");
            cameraObject.transform.SetParent(transform, false);
            recordingCamera = cameraObject.AddComponent<Camera>();
            recordingCamera.enabled = false;
            recordingCamera.fieldOfView = FieldOfView;
            recordingCamera.clearFlags = CameraClearFlags.SolidColor;
            recordingCamera.backgroundColor = Backdrop;
            recordingCamera.cullingMask = 1 << recordingLayer;
            recordingCamera.nearClipPlane = 0.5f;
            recordingCamera.farClipPlane = 5000.0f;
            recordingCamera.aspect = FrameWidth / (float)FrameHeight;
            UniversalAdditionalCameraData cameraData = recordingCamera.GetUniversalAdditionalCameraData();
            cameraData.renderPostProcessing = false;
            cameraData.renderShadows = false;
            multisampledTarget = new RenderTexture(FrameWidth, FrameHeight, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                { name = "Process Recording Target", antiAliasing = 8 };
            resolvedTarget = new RenderTexture(FrameWidth, FrameHeight, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                { name = "Process Recording Resolved" };
            frameReadback = new Texture2D(FrameWidth, FrameHeight, TextureFormat.RGB24, false, false);
        }

        private void DestroyRenderingObjects()
        {
            if (multisampledTarget != null) multisampledTarget.Release();
            if (resolvedTarget != null) resolvedTarget.Release();
            foreach (UnityEngine.Object resource in new UnityEngine.Object[] { multisampledTarget, resolvedTarget, frameReadback,
                surfaceMesh, surfaceMaterial, coverageTexture, metricsTexture, surfaceObject })
                if (resource != null) Destroy(resource);
            if (recordingCamera != null) Destroy(recordingCamera.gameObject);
        }

        private void OnDestroy()
        {
            if (generator != null && ReferenceEquals(generator.ProcessObserver, this)) generator.ProcessObserver = null;
            DestroyRenderingObjects();
        }

        private Texture2D MakeTexture(string textureName)
        {
            return new Texture2D(resolution, resolution, TextureFormat.RGBAFloat, false, true)
                { name = textureName, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        }

        private string SegmentFolder(string segment)
        {
            string folder = Path.Combine(outputDirectory, segment);
            Directory.CreateDirectory(folder);
            return folder;
        }

        private static int CountFiles(string folder) => Directory.GetFiles(folder, "frame_*.png").Length;

        private static int FindUnusedLayer()
        {
            for (int layer = 8; layer < 32; layer++)
                if (string.IsNullOrEmpty(LayerMask.LayerToName(layer))) return layer;
            Debug.Assert(false, "Process recording needs one unnamed layer to draw on alone.");
            throw new InvalidOperationException("No unnamed layer is free for the process recording.");
        }
    }
}
