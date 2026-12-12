using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// A named mesh habitat for locations built at runtime, which have no subscene to bake
    /// <see cref="MeshHabitatAuthoring"/>. While enabled it owns one invisible habitat entity at this transform;
    /// <see cref="MeshHabitatSetupSystem"/> processes it like a baked one, so static species such as floating
    /// sargassum can spawn on it. Disabling or destroying the object (leaving or regenerating the location)
    /// removes the entity and frees its mesh data, so no other location sees the habitat.
    /// </summary>
    public sealed class RuntimeMeshHabitat : MonoBehaviour
    {
        private string habitatName;
        private Mesh mesh;
        private Entity entity = Entity.Null;

        /// <summary>
        /// Creates an inactive child holding the habitat and activates it, so the entity exists while the parent
        /// is active.
        /// </summary>
        public static RuntimeMeshHabitat Create(Transform parent, string habitatName, Mesh mesh,
            Vector3 position, Quaternion rotation, Vector3 scale)
        {
            Debug.Assert(parent != null, "A runtime mesh habitat needs a parent.");
            Debug.Assert(!string.IsNullOrEmpty(habitatName), "A runtime mesh habitat needs a name.");
            Debug.Assert(mesh != null && mesh.isReadable, "A runtime mesh habitat needs a readable mesh.");
            GameObject habitatObject = new GameObject(habitatName + " Habitat");
            habitatObject.SetActive(false);
            habitatObject.transform.SetParent(parent, false);
            habitatObject.transform.SetPositionAndRotation(position, rotation);
            habitatObject.transform.localScale = scale;
            RuntimeMeshHabitat habitat = habitatObject.AddComponent<RuntimeMeshHabitat>();
            habitat.habitatName = habitatName;
            habitat.mesh = mesh;
            habitatObject.SetActive(true);
            return habitat;
        }

        private void OnEnable()
        {
            Debug.Assert(mesh != null, "Create runtime mesh habitats with RuntimeMeshHabitat.Create.");
            Debug.Assert(entity == Entity.Null, "A runtime mesh habitat owns one entity.");
            World world = World.DefaultGameObjectInjectionWorld;
            Debug.Assert(world != null && world.IsCreated, "Runtime mesh habitats require the default ECS world.");
            EntityManager entityManager = world.EntityManager;
            entity = entityManager.CreateEntity();
            entityManager.SetName(entity, habitatName + " Habitat");
            entityManager.AddComponentData(entity, new MeshHabitatComponent { HabitatName = habitatName });
            entityManager.AddComponentData(entity, new LocalToWorld { Value = (float4x4)transform.localToWorldMatrix });
            entityManager.AddComponentObject(entity, new InvisibleMeshHabitatComponent { mesh = mesh });
        }

        private void OnDisable()
        {
            Debug.Assert(entity != Entity.Null, "An enabled runtime mesh habitat owns an entity.");
            World world = World.DefaultGameObjectInjectionWorld;
            // On quit the world goes first; MeshHabitatSetupSystem.OnDestroy frees the mesh data then.
            if (world == null || !world.IsCreated)
            {
                entity = Entity.Null;
                return;
            }
            EntityManager entityManager = world.EntityManager;
            entityManager.CompleteAllTrackedJobs();
            if (entityManager.HasComponent<MeshHabitatBlobRef>(entity))
            {
                MeshHabitatBlobRef blobRef = entityManager.GetComponentData<MeshHabitatBlobRef>(entity);
                if (blobRef.BlobRef.IsCreated)
                {
                    blobRef.BlobRef.Dispose();
                }
            }
            entityManager.DestroyEntity(entity);
            entity = Entity.Null;
            MeshHabitatSetupSystem.NotifyAvailabilityChanged();
        }
    }
}
