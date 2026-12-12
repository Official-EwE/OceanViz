using Unity.Entities;

namespace OceanViz3
{
    /// <summary>
    /// Component holding data required for distance culling.
    /// </summary>
    public struct CullingComponent : IComponentData
    {
        /// <summary>
        /// Per-entity maximum distance from the camera before the entity is disabled.
        /// </summary>
        public float MaxDistance;

        /// <summary>
        /// Largest dimension of the entity's mesh so live turbidity visibility caps keep large silhouettes visible.
        /// </summary>
        public float MeshLargestDimension;
    }
} 