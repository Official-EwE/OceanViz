using UnityEngine;
using UnityEditor;
using Unity.Entities;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Transforms;
using System.Collections.Generic;
using OceanViz3;
using System.Collections;
using System.Threading.Tasks;
using System;
using UnityEngine.Animations;
using UnityEngine.Playables;
using GLTFast;
using System.IO;
using static GLTFast.AnimationMethod;

/// <summary>
/// System responsible for managing bone animated entities in a hybrid ECS's entity to GameObject mapping.
/// Each active (not culled) boid of a bone-animated school gets a GameObject that follows it; culled boids lose
/// theirs. The per-frame work only touches bone-animated schools' active boids.
/// </summary>
public class BoneAnimatedEntityManager : MonoBehaviour
{
    private EntityManager entityManager;
    private EntityQuery activeBoneAnimationQuery;
    private readonly List<BoidShared> uniqueBoidShared = new List<BoidShared>();
    private readonly List<Entity> entitiesToRemove = new List<Entity>();
    private Dictionary<Entity, GameObject> entityToGameObject = new Dictionary<Entity, GameObject>();
    private Dictionary<int, DynamicEntitiesGroup> dynamicEntityGroups = new Dictionary<int, DynamicEntitiesGroup>();
    private Dictionary<int, GameObject> templateModels = new Dictionary<int, GameObject>();

    private Vector4 GetViewScaleMultipliers(DynamicEntitiesGroup group)
    {
        float[] multipliers = group.GetViewSizeMultipliersCopy();
        return new Vector4(multipliers[0], multipliers[1], multipliers[2], multipliers[3]);
    }
    
    private void Start()
    {
        entityManager = World.DefaultGameObjectInjectionWorld.EntityManager;
    }

    private void Update()
    {
        UpdateQueryFilter();

        // Release the objects of boids that were destroyed or culled since the last frame.
        entitiesToRemove.Clear();
        foreach (var kvp in entityToGameObject)
        {
            if (!entityManager.Exists(kvp.Key) || entityManager.HasComponent<Disabled>(kvp.Key))
            {
                if (kvp.Value != null)
                {
                    Destroy(kvp.Value);
                }
                entitiesToRemove.Add(kvp.Key);
            }
        }
        foreach (var entity in entitiesToRemove)
        {
            entityToGameObject.Remove(entity);
        }

        // Only active boids of bone-animated schools need objects. Selecting them per school, and leaving culled
        // boids out of the query, keeps this independent of how many shader-animated or culled boids exist.
        uniqueBoidShared.Clear();
        entityManager.GetAllUniqueSharedComponentsManaged(uniqueBoidShared);
        foreach (BoidShared boidShared in uniqueBoidShared)
        {
            if (!boidShared.BoneAnimated)
            {
                continue;
            }

            activeBoneAnimationQuery.SetSharedComponentFilterManaged(boidShared);
            using NativeArray<Entity> entities = activeBoneAnimationQuery.ToEntityArray(Allocator.Temp);
            foreach (var entity in entities)
            {
                if (!entityToGameObject.TryGetValue(entity, out GameObject go))
                {
                    CreateGameObjectPair(entity);
                }
                else if (go != null)
                {
                    UpdateGameObject(entity, go);
                }
            }
        }
        activeBoneAnimationQuery.ResetFilter();
    }

    private void UpdateGameObject(Entity entity, GameObject go)
    {
        var localToWorld = entityManager.GetComponentData<LocalToWorld>(entity);
        go.transform.position = localToWorld.Position;
        go.transform.rotation = localToWorld.Rotation;
        go.transform.localScale = new Vector3(localToWorld.Value.Scale().x,
                                            localToWorld.Value.Scale().y,
                                            localToWorld.Value.Scale().z);

        // Update animation speed
        var legacyAnimation = go.GetComponentInChildren<Animation>();
        if (legacyAnimation != null)
        {
            var boidUnique = entityManager.GetComponentData<BoidUnique>(entity);
            foreach (AnimationState state in legacyAnimation)
            {
                state.speed = boidUnique.MoveSpeedModifier;
            }
        }

        var renderer = go.GetComponentInChildren<SkinnedMeshRenderer>();
        if (renderer != null)
        {
            var material = renderer.material;
            material.SetFloat("_AccumulatedTime",
                entityManager.GetComponentData<AccumulatedTimeOverride>(entity).Value);
            material.SetVector("_ScreenDisplayStart",
                entityManager.GetComponentData<ScreenDisplayStartOverride>(entity).Value);
            material.SetVector("_ScreenDisplayEnd",
                entityManager.GetComponentData<ScreenDisplayEndOverride>(entity).Value);
        }
    }

    private void UpdateQueryFilter()
    {
        if (activeBoneAnimationQuery == default)
        {
            // Culled boids carry Disabled and spawn prototypes carry Prefab; the default options leave both out.
            activeBoneAnimationQuery = entityManager.CreateEntityQuery(
                new EntityQueryDesc
                {
                    All = new Unity.Entities.ComponentType[]
                    {
                        Unity.Entities.ComponentType.ReadOnly<BoidShared>(),
                        Unity.Entities.ComponentType.ReadOnly<LocalToWorld>(),
                        Unity.Entities.ComponentType.ReadOnly<BoidUnique>()
                    }
                }
            );
        }
    }

    public void RegisterDynamicEntityGroup(DynamicEntitiesGroup group, GameObject template)
    {
        // Remove any existing registration first
        if (dynamicEntityGroups.ContainsKey(group.DynamicEntityId))
        {
            UnregisterDynamicEntityGroup(group);
        }

        dynamicEntityGroups[group.DynamicEntityId] = group;
        templateModels[group.DynamicEntityId] = template;
        template.transform.parent = transform;
        Debug.Log($"[BoneAnimatedEntityManager] Successfully registered template for {group.name}");
    }

    private void CreateGameObjectPair(Entity entity)
    {
        var boidShared = entityManager.GetSharedComponentManaged<BoidShared>(entity);
        
        if (!dynamicEntityGroups.TryGetValue(boidShared.DynamicEntityId, out var group))
        {
            Debug.LogError($"[BoneAnimatedEntityManager] No DynamicEntitiesGroup found for entity {boidShared.DynamicEntityId}_{boidShared.BoidSchoolId}");
            return;
        }

        if (!templateModels.TryGetValue(boidShared.DynamicEntityId, out var template))
        {
            Debug.LogError($"[BoneAnimatedEntityManager] No template model found for entity {boidShared.DynamicEntityId}_{boidShared.BoidSchoolId}");
            return;
        }

        GameObject go = new GameObject($"BoneAnimatedMesh_{boidShared.DynamicEntityId}_{boidShared.BoidSchoolId}");
        go.transform.parent = transform;

        GameObject instance = Instantiate(template, go.transform);
        instance.name = $"Model_{boidShared.DynamicEntityId}_{boidShared.BoidSchoolId}";
        instance.SetActive(true);
        
        var boidUnique = entityManager.GetComponentData<BoidUnique>(entity);
        var renderer = instance.GetComponentInChildren<SkinnedMeshRenderer>();
        if (renderer != null)
        {
            var material = renderer.material;
            BoidViewScalingShaderSettings.ApplyTo(material, GetViewScaleMultipliers(group));
            material.SetFloat("_AnimationSpeed", 
                entityManager.GetComponentData<AnimationSpeedOverride>(entity).Value);
            material.SetFloat("_SineWavelength", entityManager.GetComponentData<SineWavelengthOverride>(entity).Value);
            var sineDeform = entityManager.GetComponentData<SineDeformationAmplitudeOverride>(entity).Value;
            material.SetVector("_SineDeformationAmplitude", new Vector4(sineDeform.x, sineDeform.y, sineDeform.z, 0));
            material.SetFloat("_Secondary1AnimationAmplitude", entityManager.GetComponentData<Secondary1AnimationAmplitudeOverride>(entity).Value);
            material.SetFloat("_InvertSecondary1Animation", entityManager.GetComponentData<InvertSecondary1AnimationOverride>(entity).Value);
            var sec2Anim = entityManager.GetComponentData<Secondary2AnimationAmplitudeOverride>(entity).Value;
            material.SetVector("_Secondary2AnimationAmplitude", new Vector4(sec2Anim.x, sec2Anim.y, sec2Anim.z, 0));
            material.SetFloat("_InvertSecondary2Animation", entityManager.GetComponentData<InvertSecondary2AnimationOverride>(entity).Value);
            var sideToSide = entityManager.GetComponentData<SideToSideAmplitudeOverride>(entity).Value;
            material.SetVector("_SideToSideAmplitude", new Vector4(sideToSide.x, sideToSide.y, sideToSide.z, 0));
            var yaw = entityManager.GetComponentData<YawAmplitudeOverride>(entity).Value;
            material.SetVector("_YawAmplitude", new Vector4(yaw.x, yaw.y, yaw.z, 0));
            var rolling = entityManager.GetComponentData<RollingSpineAmplitudeOverride>(entity).Value;
            material.SetVector("_RollingSpineAmplitude", new Vector4(rolling.x, rolling.y, rolling.z, 0));
            material.SetFloat("_MeshZMin", entityManager.GetComponentData<MeshZMinOverride>(entity).Value);
            material.SetFloat("_MeshZMax", entityManager.GetComponentData<MeshZMaxOverride>(entity).Value);
            material.SetFloat("_PositiveYClip", entityManager.GetComponentData<PositiveYClipOverride>(entity).Value);
            material.SetFloat("_NegativeYClip", entityManager.GetComponentData<NegativeYClipOverride>(entity).Value);
            material.SetFloat("_AccumulatedTime", 
                entityManager.GetComponentData<AccumulatedTimeOverride>(entity).Value);
            material.SetVector("_ScreenDisplayStart", 
                entityManager.GetComponentData<ScreenDisplayStartOverride>(entity).Value);
            material.SetVector("_ScreenDisplayEnd", 
                entityManager.GetComponentData<ScreenDisplayEndOverride>(entity).Value);
        }

        var legacyAnimation = instance.GetComponentInChildren<Animation>();
        if (legacyAnimation != null)
        {
            legacyAnimation.wrapMode = WrapMode.Loop;
            foreach (AnimationState state in legacyAnimation)
            {
                state.speed = boidUnique.MoveSpeedModifier;
            }
            legacyAnimation.Play();
        }
        
        entityToGameObject.Add(entity, go);
    }

    public void ReloadGroupModels(DynamicEntitiesGroup group)
    {
        var newTemplate = group.GetTemplateGameObject();
        if (newTemplate == null)
        {
            Debug.LogError($"[BoneAnimatedEntityManager] No template available for {group.name}");
            return;
        }

        if (templateModels.TryGetValue(group.DynamicEntityId, out var oldTemplate))
        {
            Destroy(oldTemplate);
        }
        templateModels[group.DynamicEntityId] = newTemplate;
        newTemplate.transform.parent = transform;

        // Update all existing instances
        foreach (var kvp in entityToGameObject)
        {
            var entity = kvp.Key;
            var go = kvp.Value;
            
            if (!entityManager.Exists(entity)) continue;
            
            var boidShared = entityManager.GetSharedComponentManaged<BoidShared>(entity);
            if (boidShared.DynamicEntityId == group.DynamicEntityId)
            {
                foreach (Transform child in go.transform)
                {
                    Destroy(child.gameObject);
                }
                
                foreach (Transform child in newTemplate.transform)
                {
                    Instantiate(child.gameObject, go.transform);
                }
            }
        }

        RefreshViewScaleMultipliers(group);
    }

    public void RefreshViewScaleMultipliers(DynamicEntitiesGroup group)
    {
        Vector4 viewScaleMultipliers = GetViewScaleMultipliers(group);

        if (templateModels.TryGetValue(group.DynamicEntityId, out var template) && template != null)
        {
            foreach (var renderer in template.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                BoidViewScalingShaderSettings.ApplyTo(renderer.material, viewScaleMultipliers);
            }
        }

        foreach (var kvp in entityToGameObject)
        {
            Entity entity = kvp.Key;
            GameObject go = kvp.Value;
            if (go == null || !entityManager.Exists(entity))
            {
                continue;
            }

            BoidShared boidShared = entityManager.GetSharedComponentManaged<BoidShared>(entity);
            if (boidShared.DynamicEntityId != group.DynamicEntityId)
            {
                continue;
            }

            var renderer = go.GetComponentInChildren<SkinnedMeshRenderer>();
            if (renderer != null)
            {
                BoidViewScalingShaderSettings.ApplyTo(renderer.material, viewScaleMultipliers);
            }
        }
    }

    public void UnregisterDynamicEntityGroup(DynamicEntitiesGroup group)
    {
        if (templateModels.TryGetValue(group.DynamicEntityId, out var template))
        {
            Destroy(template);
            templateModels.Remove(group.DynamicEntityId);
        }
        dynamicEntityGroups.Remove(group.DynamicEntityId);
    }

    private void OnDestroy()
    {
        foreach (var go in entityToGameObject.Values)
        {
            if (go != null)
            {
                Destroy(go);
            }
        }
        entityToGameObject.Clear();
    }
} 
