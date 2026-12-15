using UnityEngine;

namespace Glor
{
    [RequireComponent(typeof(Camera))]
    public sealed class CameraRoute : MonoBehaviour
    {
        [SerializeField] private bool loop = true;
        [SerializeField, Min(1)] private float period = 10f;
        private float startedAt;

        private void OnEnable() => startedAt = Time.unscaledTime;

        private void Update()
        {
            if (loop)
                SetPose(transform, Mathf.Repeat((Time.unscaledTime - startedAt) / period, 1f));
        }

        public static void SetPose(Transform cameraTransform, float fraction)
        {
            float angle = fraction * 2f * Mathf.PI;
            cameraTransform.SetPositionAndRotation(
                new Vector3(33.42f + Mathf.Sin(angle) * 8f, 3.535f + 4f * (1f - Mathf.Cos(angle)),
                    134.87f + Mathf.Sin(2f * angle) * 4f),
                Quaternion.Euler(4f + 8f * (1f - Mathf.Cos(angle)), 64.8f - 360f * fraction, 0f));
        }
    }
}
