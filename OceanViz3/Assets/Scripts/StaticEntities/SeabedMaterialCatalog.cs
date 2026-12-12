using System;
using System.Collections.Generic;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Project-wide meaning of terrain layers as exposed seabed materials. Authored and procedural locations
    /// both read their terrain alphamaps through this catalog, so static species placement uses one material
    /// description everywhere. Tools > OceanViz > Rebuild Seabed Material Catalog maintains the Resources asset.
    /// </summary>
    public sealed class SeabedMaterialCatalog : ScriptableObject
    {
        public const string ResourcePath = "SeabedMaterialCatalog";

        [Serializable]
        public struct Entry
        {
            public TerrainLayer layer;
            public SeabedMaterial material;
        }

        public List<Entry> entries = new List<Entry>();

        public bool TryGetMaterial(TerrainLayer layer, out SeabedMaterial material)
        {
            material = SeabedMaterial.Rock;
            if (layer == null)
            {
                return false;
            }
            foreach (Entry entry in entries)
            {
                if (entry.layer == layer)
                {
                    material = entry.material;
                    return true;
                }
            }
            return false;
        }

        public static SeabedMaterialCatalog Load()
        {
            SeabedMaterialCatalog catalog = Resources.Load<SeabedMaterialCatalog>(ResourcePath);
            Debug.Assert(catalog != null, "Resources/" + ResourcePath + " is required for static entity placement.");
            if (catalog == null)
            {
                throw new InvalidOperationException("The seabed material catalog is missing from Resources.");
            }
            return catalog;
        }
    }
}
