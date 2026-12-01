using UnityEngine;

namespace YARG.Gameplay
{
    /// <summary>
    /// The band stage (Assets/LanStage/Resources/LanStage.fbx, kept out of git) shown behind the highway,
    /// with a camera cutting between funny close-ups. The camera only moves in the front half circle.
    /// </summary>
    public class LanStage : MonoBehaviour
    {
        private static readonly string[] BAND = { "Homer", "Tung", "CJ", "Mordecai" };

        private Transform[] _members;
        private Vector3 _center;
        private Vector3 _front;
        private Camera _camera;

        private Transform _target;
        private Vector3 _from, _to;
        private float _shotStart, _shotLength;

        /// <summary>Spawns the stage if the model is in the build. False: use the normal background.</summary>
        public static bool Spawn()
        {
            var prefab = Resources.Load<GameObject>("LanStage");
            if (prefab == null) return false;

            int layer = LayerMask.NameToLayer("Venue");
            var stage = Instantiate(prefab, Vector3.forward * 10_000f, Quaternion.identity);
            foreach (var t in stage.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = layer;

            // The castle model is single-sided in places: draw both faces
            foreach (var r in stage.GetComponentsInChildren<Renderer>(true))
            {
                foreach (var material in r.materials)
                {
                    if (material.HasProperty("_Cull")) material.SetFloat("_Cull", 0f);
                }
            }

            var anim = stage.GetComponent<Animation>();
            if (anim != null && anim.clip != null)
            {
                anim.wrapMode = WrapMode.Loop;
                anim.cullingType = AnimationCullingType.AlwaysAnimate;
                anim.Play();
            }

            var cameraObject = new GameObject("LanStage Camera") { layer = layer };
            var camera = cameraObject.AddComponent<Camera>();
            camera.cullingMask = 1 << layer;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.02f, 0.03f, 0.08f);
            camera.nearClipPlane = 0.05f;
            camera.farClipPlane = 3000f;
            cameraObject.AddComponent<VenueCameraRenderer>();

            stage.AddComponent<LanStage>()._camera = camera;
            return true;
        }

        private void Start()
        {
            _members = new Transform[BAND.Length];
            for (int i = 0; i < BAND.Length; i++) _members[i] = FindDeep(transform, BAND[i]);

            var front = FindDeep(transform, "Front");
            var count = 0;
            foreach (var member in _members)
            {
                if (member == null) continue;
                _center += Bounds(member).center;
                count++;
            }
            _center = count > 0 ? _center / count : transform.position;
            _front = front != null ? Vector3.ProjectOnPlane(front.position - _center, Vector3.up).normalized : Vector3.back;

            AddLights();
            NextShot();
        }

        private void AddLights()
        {
            int layer = gameObject.layer;
            Light Add(LightType type, Color color, float intensity, Vector3 position)
            {
                var light = new GameObject("LanStage Light") { layer = layer }.AddComponent<Light>();
                light.transform.SetParent(transform, true);
                light.type = type;
                light.color = color;
                light.intensity = intensity;
                light.cullingMask = 1 << layer;
                light.transform.position = position;
                return light;
            }

            // Moonlight from the front
            var moon = Add(LightType.Directional, new Color(0.55f, 0.65f, 1f), 0.6f, _center);
            moon.transform.rotation = Quaternion.LookRotation(-_front + Vector3.down * 0.8f);

            // Colored stage lights
            var side = Vector3.Cross(Vector3.up, _front);
            Color[] colors = { new(1f, 0.3f, 0.6f), new(0.3f, 0.6f, 1f), new(1f, 0.75f, 0.3f), new(0.5f, 1f, 0.5f) };
            for (int i = 0; i < colors.Length; i++)
            {
                var position = _center + side * (i * 2f - 3f) + _front * 3f + Vector3.up * 4f;
                var spot = Add(LightType.Spot, colors[i], 40f, position);
                spot.range = 15f;
                spot.spotAngle = 60f;
                spot.transform.rotation = Quaternion.LookRotation(_center - position);
            }
        }

        private void NextShot()
        {
            _shotStart = Time.time;
            _shotLength = Random.Range(2.5f, 4.5f);

            // One in four shots is a wide shot of the whole band
            bool wide = Random.value < 0.25f;
            _target = wide ? null : _members[Random.Range(0, _members.Length)];

            float distance = wide ? Random.Range(7f, 10f) : Random.Range(0.9f, 2.2f);
            // Front half circle only: never more than 90° to either side of the front
            float yaw = Random.Range(-80f, 80f);
            float pitch = Random.Range(-15f, 35f);
            var direction = Quaternion.AngleAxis(yaw, Vector3.up) * _front;
            direction = Quaternion.AngleAxis(-pitch, Vector3.Cross(Vector3.up, direction)) * direction;

            var drift = Quaternion.AngleAxis(Random.Range(-12f, 12f), Vector3.up) * direction;
            _from = direction * distance;
            _to = drift * distance * Random.Range(0.85f, 1.1f);
        }

        private void LateUpdate()
        {
            if (_camera == null) return;
            if (Time.time - _shotStart > _shotLength) NextShot();

            var focus = _target != null ? Bounds(_target).center + Vector3.up * 0.2f : _center + Vector3.up * 1f;
            float t = (Time.time - _shotStart) / _shotLength;
            var position = focus + Vector3.Lerp(_from, _to, t);
            position.y = Mathf.Max(position.y, transform.position.y + 0.3f);

            _camera.transform.position = position;
            _camera.transform.LookAt(focus);
            _camera.fieldOfView = _target != null ? 40f : 50f;
        }

        private static Bounds Bounds(Transform root)
        {
            var renderers = root.GetComponentsInChildren<Renderer>();
            if (renderers.Length == 0) return new Bounds(root.position, Vector3.zero);

            var bounds = renderers[0].bounds;
            foreach (var r in renderers) bounds.Encapsulate(r.bounds);
            return bounds;
        }

        private static Transform FindDeep(Transform root, string name)
        {
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t.name == name) return t;
            }
            return null;
        }

        private void OnDestroy()
        {
            if (_camera != null) Destroy(_camera.gameObject);
        }
    }
}
