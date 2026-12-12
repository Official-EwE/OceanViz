using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace OceanViz3
{
    /// <summary>
    /// Disables/Enables entities based on their distance to the camera.
    /// Parallel jobs collect the entities to switch, then each direction is applied as one batched structural change.
    /// </summary>
    [BurstCompile]
    [RequireMatchingQueriesForUpdate]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)] // Run early
    public partial struct DistanceCullingSystem : ISystem
    {
        private const float ENABLE_DISTANCE_MULTIPLIER = 0.95f;
        private const int MAX_ENTITIES_DISABLED_PER_FRAME = 4096;
        private const int MAX_ENTITIES_ENABLED_PER_FRAME = 4096;

        private EntityQuery sceneDataQuery;
        private EntityQuery cullingEnabledQuery;
        private EntityQuery cullingDisabledQuery;

        public void OnCreate(ref SystemState state)
        {
            sceneDataQuery = state.EntityManager.CreateEntityQuery(typeof(SceneData));
            state.RequireForUpdate(sceneDataQuery);

            // Query for entities that ARE currently enabled
            cullingEnabledQuery = SystemAPI.QueryBuilder()
                .WithAll<CullingComponent, LocalToWorld>()
                .WithNone<Disabled>() // Exclude already disabled entities
                .Build();

            // Query for entities that ARE currently disabled
            cullingDisabledQuery = SystemAPI.QueryBuilder()
                .WithAll<CullingComponent, LocalToWorld, Disabled>() // Require disabled entities
                .WithOptions(EntityQueryOptions.IncludeDisabledEntities) // Necessary to find disabled entities
                .Build();
        }

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            int enabledCount = cullingEnabledQuery.CalculateEntityCount();
            int disabledCount = cullingDisabledQuery.CalculateEntityCount();
            if (enabledCount == 0 && disabledCount == 0) return;

            SceneData sceneData = sceneDataQuery.GetSingleton<SceneData>();
            float3 cameraPosition = sceneData.CameraPosition;
            float visibilityMaxDistance = sceneData.VisibilityMaxDistance;

            // Parallel jobs collect the entities to switch; structural changes are batched and capped per frame
            // so fast camera movement cannot trigger a single-frame stall.
            NativeList<Entity> toDisable = new NativeList<Entity>(math.max(1, enabledCount), Allocator.TempJob);
            NativeList<Entity> toEnable = new NativeList<Entity>(math.max(1, disabledCount), Allocator.TempJob);
            var disableJob = new DisableOutOfRangeJob
            {
                CameraPosition = cameraPosition,
                VisibilityMaxDistance = visibilityMaxDistance,
                Result = toDisable.AsParallelWriter()
            };
            var disableHandle = disableJob.ScheduleParallel(cullingEnabledQuery, state.Dependency);

            var enableJob = new EnableInRangeJob
            {
                CameraPosition = cameraPosition,
                VisibilityMaxDistance = visibilityMaxDistance,
                EnableDistanceMultiplier = ENABLE_DISTANCE_MULTIPLIER,
                Result = toEnable.AsParallelWriter()
            };
            var enableHandle = enableJob.ScheduleParallel(cullingDisabledQuery, disableHandle);
            enableHandle.Complete();

            if (toDisable.Length > 0)
            {
                int disableCount = math.min(toDisable.Length, MAX_ENTITIES_DISABLED_PER_FRAME);
                state.EntityManager.AddComponent<Disabled>(toDisable.AsArray().GetSubArray(0, disableCount));
            }
            if (toEnable.Length > 0)
            {
                int enableCount = math.min(toEnable.Length, MAX_ENTITIES_ENABLED_PER_FRAME);
                state.EntityManager.RemoveComponent<Disabled>(toEnable.AsArray().GetSubArray(0, enableCount));
            }
            toDisable.Dispose();
            toEnable.Dispose();
        }

        internal static float ResolveEffectiveMaxDistance(in CullingComponent cullingData, float visibilityMaxDistance)
        {
            if (visibilityMaxDistance <= 0.0f)
            {
                return cullingData.MaxDistance;
            }

            float visibilityCap = visibilityMaxDistance + math.max(0.0f, cullingData.MeshLargestDimension) * 0.5f;
            return math.min(cullingData.MaxDistance, visibilityCap);
        }

        /// <summary>
        /// Job to collect enabled entities that are out of range.
        /// </summary>
        [BurstCompile]
        partial struct DisableOutOfRangeJob : IJobEntity
        {
            [ReadOnly] public float3 CameraPosition;
            [ReadOnly] public float VisibilityMaxDistance;
            public NativeList<Entity>.ParallelWriter Result;

            // Reads CullingComponent and LocalToWorld for currently ENABLED entities.
            void Execute(Entity entity, in CullingComponent cullingData, in LocalToWorld localToWorld)
            {
                float maxDistance = ResolveEffectiveMaxDistance(in cullingData, VisibilityMaxDistance);
                float maxDistanceSq = maxDistance * maxDistance;
                float distanceSq = math.distancesq(localToWorld.Position, CameraPosition);

                if (distanceSq > maxDistanceSq)
                {
                    Result.AddNoResize(entity);
                }
            }
        }

        /// <summary>
        /// Job to collect disabled entities that are back in range.
        /// </summary>
        [BurstCompile]
        partial struct EnableInRangeJob : IJobEntity
        {
            [ReadOnly] public float3 CameraPosition;
            [ReadOnly] public float VisibilityMaxDistance;
            [ReadOnly] public float EnableDistanceMultiplier;
            public NativeList<Entity>.ParallelWriter Result;

            // Reads CullingComponent and LocalToWorld for currently DISABLED entities.
            // The presence of the Disabled component is implicit from the query.
            void Execute(Entity entity, in CullingComponent cullingData, in LocalToWorld localToWorld)
            {
                float maxDistance = ResolveEffectiveMaxDistance(in cullingData, VisibilityMaxDistance);
                float enableDistance = maxDistance * EnableDistanceMultiplier;
                float maxDistanceSq = enableDistance * enableDistance;
                float distanceSq = math.distancesq(localToWorld.Position, CameraPosition);

                if (distanceSq <= maxDistanceSq)
                {
                    Result.AddNoResize(entity);
                }
            }
        }
    }
}
