using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.Rendering.Universal;

namespace Glor
{
    [DisallowMultipleComponent, RequireComponent(typeof(VegetationField))]
    public sealed class PandazoleLongShadows : MonoBehaviour
    {
        [SerializeField, Min(0f)] private float vegetationDistance = 200f;
        [SerializeField, Min(0f)] private float urpDistance = 287f;
        [SerializeField, Min(0f)] private float hdrpDistance = 525f;

        private VegetationField field;
        private UniversalRenderPipelineAsset activeUrp;
        private float originalUrpDistance;
        private int originalUrpCascadeCount;
        private Vector3 originalUrpSplits;
        private Volume hdrpVolume;
        private VolumeProfile hdrpProfile;
        private HDShadowSettings hdrpShadows;

        private void OnEnable() => field = GetComponent<VegetationField>();

        private void Update()
        {
            var pipeline = VegetationField.Mode is VegetationField.RenderMode.Glor092 or VegetationField.RenderMode.Glor093 or VegetationField.RenderMode.Glor094 or VegetationField.RenderMode.Glor095 or VegetationField.RenderMode.Glor10
                ? GraphicsSettings.currentRenderPipeline : null;
            var urp = pipeline as UniversalRenderPipelineAsset;
            if (activeUrp != urp)
            {
                RestoreUrp();
                if (urp != null)
                {
                    activeUrp = urp;
                    originalUrpDistance = urp.shadowDistance;
                    originalUrpCascadeCount = urp.shadowCascadeCount;
                    originalUrpSplits = urp.cascade4Split;
                    urp.shadowCascadeCount = 4;
                    urp.cascade4Split = new Vector3(.07f, .20f, .45f);
                }
            }

            if (urp != null)
                urp.shadowDistance = urpDistance;

            bool hdrp = pipeline is HDRenderPipelineAsset;
            if (hdrp && hdrpVolume == null)
                CreateHdrpVolume();
            if (hdrpVolume != null)
                hdrpVolume.enabled = hdrp;
            if (hdrp)
                hdrpShadows.maxShadowDistance.value = hdrpDistance;

            field.ShadowDistanceOverride = pipeline is UniversalRenderPipelineAsset or HDRenderPipelineAsset
                ? Mathf.Min(vegetationDistance, hdrp ? hdrpDistance : urpDistance) : null;
        }

        private void CreateHdrpVolume()
        {
            hdrpProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            hdrpShadows = hdrpProfile.Add<HDShadowSettings>();
            hdrpShadows.maxShadowDistance.Override(hdrpDistance);
            hdrpShadows.cascadeShadowSplitCount.Override(4);
            // Set the splits from far to near because HDRP clamps each split against its neighbors.
            hdrpShadows.cascadeShadowSplit2.Override(.34f);
            hdrpShadows.cascadeShadowSplit1.Override(.11f);
            hdrpShadows.cascadeShadowSplit0.Override(.025f);
            hdrpVolume = gameObject.AddComponent<Volume>();
            hdrpVolume.hideFlags = HideFlags.DontSave;
            hdrpVolume.isGlobal = true;
            hdrpVolume.priority = 1000f;
            hdrpVolume.sharedProfile = hdrpProfile;
        }

        private void OnDisable()
        {
            RestoreUrp();
            if (hdrpVolume != null)
                hdrpVolume.enabled = false;
            if (field != null)
                field.ShadowDistanceOverride = null;
        }

        private void OnDestroy()
        {
            if (hdrpVolume != null)
                Destroy(hdrpVolume);
            if (hdrpShadows != null)
                Destroy(hdrpShadows);
            if (hdrpProfile != null)
                Destroy(hdrpProfile);
        }

        private void RestoreUrp()
        {
            if (activeUrp == null)
                return;
            activeUrp.shadowDistance = originalUrpDistance;
            activeUrp.shadowCascadeCount = originalUrpCascadeCount;
            activeUrp.cascade4Split = originalUrpSplits;
            activeUrp = null;
        }
    }
}
