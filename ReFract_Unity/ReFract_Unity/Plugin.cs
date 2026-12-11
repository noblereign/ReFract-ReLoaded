#nullable disable

using AmplifyOcclusion;
using BepInEx;
using HarmonyLib;
using InterprocessLib;
using ReFract.Shared;
using Renderite.Shared;
using Renderite.Unity;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;

namespace ReFract;

/// <summary>
/// This component is added to every camera managed by Re:Fract.
/// Its sole purpose is to ensure that when the camera GameObject is destroyed,
/// the "ReFract_Volume" child object is also explicitly destroyed. This prevents
/// the volume from being orphaned and left in the scene root.
/// </summary>
public class ReFractVolumeTracker : MonoBehaviour
{
    public GameObject VolumeObject;

    void OnDestroy()
    {
        if (VolumeObject != null)
        {
            Destroy(VolumeObject);
        }
        else
        {
            var child = transform.Find("ReFract_Volume");
            if (child != null) Destroy(child.gameObject);
        }
    }
}

[BepInPlugin("dog.glacier.ReFractUnity", "Re:Fract // Reloaded (for Unity)", "1.1.0")]
public class Plugin : BaseUnityPlugin
{
    internal static ReFractConfig BoundConfig { get; private set; } = null!;
    private Messenger _msg;
    private static readonly Dictionary<int, List<UnityEngine.Camera>> _cameraCache = [];
    private static readonly Dictionary<int, bool> _removeAlphaCameras = [];
    private readonly ConcurrentQueue<Action> _mainThreadQueue = new();
    
    public static Dictionary<string, Type> TypeLookups = new()
	{
        { "AmbientOcclusion", typeof(AmbientOcclusion) },
        { "AutoExposure", typeof(AutoExposure) },
        { "Bloom", typeof(Bloom) },
        { "ChromaticAberration", typeof(ChromaticAberration) },
        { "ColorGrading", typeof(ColorGrading) },
        { "DepthOfField", typeof(DepthOfField) },
        { "Grain", typeof(Grain) },
        { "LensDistortion", typeof(LensDistortion) },
        { "MotionBlur", typeof(MotionBlur) },
        { "ScreenSpaceReflections", typeof(ScreenSpaceReflections) },
        { "Vignette", typeof(Vignette) },
        // Including amplify occlusion stuff specifically since they do post processing, but aren't part of the bundle stack
        { "AmplifyOcclusionBase", typeof(AmplifyOcclusionEffect) }, // Point older cameras at the new type, since AO got updated in 2026.4.16.1327 and the types completely changed
        { "AmplifyOcclusionEffect", typeof(AmplifyOcclusionEffect) } 
    };
    // TypeLookups will be used to easily get a type from one specified in a dynamic variable name string

    void Awake()
	{
        Debug.Log($"[Re:Fract] Binding configs");
        BoundConfig = new ReFractConfig(base.Config);
        Debug.Log($"[Re:Fract] Setting up interprocess");
        _msg = new Messenger("dog.glacier.ReFract", false, "dog.glacier.ReFract");
        _msg.ReceiveObject<ReFractCommand>("SetVariable", HandleSetVariable);
        _msg.SyncConfigEntry(BoundConfig.debugLogging);
		_msg.SyncConfigEntry(BoundConfig.forceRemoveAlpha);
		_msg.SyncConfigEntry(BoundConfig.ignoreTransparencyOnBlit);

		Application.quitting += () =>
        {
            Debug.Log("[Re:Fract] Shutting down interprocess!");
            _msg.Dispose();
        };

		BoundConfig.ignoreTransparencyOnBlit.SettingChanged += (sender, args) =>
		{
			_mainThreadQueue.Enqueue(() => TextureDisplayBlitter_Blit_Patch.UpdateAllMaterials());
		};

		Debug.Log($"[Re:Fract] Running harmony patches!");
        Harmony harmony = new("dog.glacier.ReFractUnity");
        harmony.PatchAll();
    }


    void Update()
    {
        while (_mainThreadQueue.TryDequeue(out var action))
        {
            action();
        }
    }

    private static void DoDebugLog(string input)
    {
        if (BoundConfig.debugLogging.Value)
        {
            Debug.Log(input);
        }
    }

	[HarmonyPatch(typeof(TextureDisplayBlitter), "Blit", MethodType.Enumerator)]
	public static class TextureDisplayBlitter_Blit_Patch
	{
		private static readonly List<WeakReference<Material>> _trackedMaterials = [];

		public static void UpdateAllMaterials()
		{
			bool removeAlpha = Plugin.BoundConfig.ignoreTransparencyOnBlit.Value;
			Shader targetShader = Shader.Find(removeAlpha ? "Unlit/Texture" : "Unlit/Transparent");

			if (targetShader == null) return;

			for (int i = _trackedMaterials.Count - 1; i >= 0; i--)
			{
				if (_trackedMaterials[i].TryGetTarget(out Material mat) && mat != null)
				{
					mat.shader = targetShader;
				}
				else
				{
					_trackedMaterials.RemoveAt(i); // mat doesnt exist anymore
				}
			}

			Debug.Log($"[Re:Fract] Updated {_trackedMaterials.Count} active displays to {(removeAlpha ? "Opaque" : "Transparent")}");
		}

		public static Material CreateTrackedMaterial(Shader originalShader)
		{
			bool removeAlpha = Plugin.BoundConfig.ignoreTransparencyOnBlit.Value;
			Shader actualShader = removeAlpha ? Shader.Find("Unlit/Texture") : originalShader;

			Material mat = new(actualShader);
			_trackedMaterials.Add(new WeakReference<Material>(mat));
			return mat;
		}

		[HarmonyTranspiler]
		public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var matConstructor = AccessTools.Constructor(typeof(Material), [typeof(Shader)]);
			var replacementMethod = AccessTools.Method(typeof(TextureDisplayBlitter_Blit_Patch), nameof(CreateTrackedMaterial));

			bool patched = false;

			foreach (var instruction in instructions)
			{
				if (!patched && instruction.opcode == OpCodes.Newobj && instruction.operand is MethodBase method && method == matConstructor)
				{
					instruction.opcode = OpCodes.Call;
					instruction.operand = replacementMethod;
					patched = true;
				}

				yield return instruction;
			}

			if (!patched) Debug.LogError("[Re:Fract] Transpiler failed to find Material constructor in Blit, display mirror option will be ignored");
		}
	}


	private static (WeakReference<Camera> Capture, WeakReference<Camera> Source) lastCameraPair = (new WeakReference<Camera>(null), new WeakReference<Camera>(null));

    [HarmonyPatch(typeof(CameraRenderer), "Render")]
    public static class CameraRenderer_Patch
    {
        private static FieldInfo _cameraField;
        private static FieldInfo _camera360Field;

        // Note: This method of finding the source camera is shared between Prefix and Postfix.
        private static Camera FindSourceCamera(CameraRenderTask task)
        {
            Vector3 taskPos = new(task.position.x, task.position.y, task.position.z);
            Quaternion taskRot = new(task.rotation.x, task.rotation.y, task.rotation.z, task.rotation.w);
            Camera sourceCam = null;
            float minDistance = float.MaxValue;

            foreach (var list in _cameraCache.Values)
            {
                if (list == null) continue;
                foreach (var cam in list)
                {
                    if (cam == null) continue;
                    if (!cam.isActiveAndEnabled) continue;

                    if (cam.orthographic)
                    {
                        if (task.parameters.projection != CameraProjection.Orthographic) continue;
                        if (Mathf.Abs(cam.orthographicSize - task.parameters.orthographicSize) > 0.01f) continue;
                    }
                    else
                    {
                        if (task.parameters.projection == CameraProjection.Orthographic) continue;
                        if (task.parameters.fov < 180f && Mathf.Abs(cam.fieldOfView - task.parameters.fov) > 5.0f) continue;
                    }

                    float dist = Vector3.Distance(cam.transform.position, taskPos);
                    float angle = Quaternion.Angle(cam.transform.rotation, taskRot);

                    if (dist < 2.0f && angle < 15.0f)
                    {
                        if (dist < minDistance)
                        {
                            minDistance = dist;
                            sourceCam = cam;
                        }
                    }
                }
            }
            return sourceCam;
        }
        
        private static Camera GetCaptureCamera(CameraRenderTask task)
        {
            if (task.parameters.fov >= 180f)
            {
                if (_camera360Field == null) _camera360Field = AccessTools.Field(typeof(CameraRenderer), "camera360");
                var cam360 = _camera360Field.GetValue(null);
                if (cam360 == null) return null;
                var prop = AccessTools.Property(cam360.GetType(), "Camera");
                return prop?.GetValue(cam360) as Camera;
            }
            
            if (_cameraField == null) _cameraField = AccessTools.Field(typeof(CameraRenderer), "camera");
            return _cameraField.GetValue(null) as Camera;
        }

        private static void SetAmplifyOcclusionDefaults(AmplifyOcclusionEffect amplifyOcclusion) // set to defaults as observed in the code and through unity explorer
        {
            amplifyOcclusion.ApplyMethod = AmplifyOcclusionEffect.ApplicationMethod.PostEffect;
            amplifyOcclusion.SampleCount = SampleCountLevel.Low;
            amplifyOcclusion.PerPixelNormals = AmplifyOcclusionEffect.PerPixelNormalSource.None;
            amplifyOcclusion.Intensity = 1f;
            amplifyOcclusion.Tint = new Color(0f, 0f, 0f, 1f);
            amplifyOcclusion.Radius = 4f;
            amplifyOcclusion.PowerExponent = 0.6f;
            amplifyOcclusion.Bias = 0.05f;
            amplifyOcclusion.Thickness = 1f;
            amplifyOcclusion.Downsample = true;
            amplifyOcclusion.CacheAware = true;
            amplifyOcclusion.BlurEnabled = true;
            amplifyOcclusion.BlurRadius = 4;
            amplifyOcclusion.BlurPasses = 4;
            amplifyOcclusion.BlurSharpness = 3f;
            amplifyOcclusion.FadeEnabled = true;
            amplifyOcclusion.FadeStart = 16f;
            amplifyOcclusion.FadeLength = 128f;
            amplifyOcclusion.FadeToIntensity = 0f;
            amplifyOcclusion.FadeToRadius = 2f;
            amplifyOcclusion.FadeToThickness = 1f;
            amplifyOcclusion.FadeToTint = new Color(0f, 0f, 0f, 1f);
            amplifyOcclusion.FadeToPowerExponent = 1;
            amplifyOcclusion.FilterEnabled = false;
            amplifyOcclusion.FilterDownsample = true;
            amplifyOcclusion.FilterBlending = 0.8f;
            amplifyOcclusion.FilterResponse = 0.5f;
            amplifyOcclusion.useMRTBlendingFallback = false;
        }

        [HarmonyPrefix]
        public static void Prefix(CameraRenderTask task, out Camera __state)
        {
            __state = null;
            var captureCam = GetCaptureCamera(task);
            if (captureCam == null) return;

            var amplifyOcclusion = captureCam.GetComponent<AmplifyOcclusionEffect>();

            var sourceCam = FindSourceCamera(task);
            __state = sourceCam;

            var rootVolume = captureCam.gameObject.GetComponent<PostProcessVolume>();
            var childTransform = captureCam.transform.Find("ReFract_Volume");
            var childVolume = childTransform?.GetComponent<PostProcessVolume>();

            if (sourceCam != null)
            {
                Debug.Log($"[Re:Fract] Syncing PostProcess from '{sourceCam.GetInstanceID()}' to Capture Camera.");

                lastCameraPair.Capture.SetTarget(captureCam); // store the used cameras temporarily so we can handle postprocessing ourselves later
                lastCameraPair.Source.SetTarget(sourceCam); // this should probably be fine as long as nothing takes like two photos at once i think


                var sourceVolume = sourceCam.GetComponentInChildren<PostProcessVolume>();
                if (sourceVolume != null && sourceVolume.profile != null)
                {
                    int ignoreRaycastLayer = LayerMask.NameToLayer("Ignore Raycast");
                    if (childVolume == null)
                    {
                        var child = new GameObject("ReFract_Volume");
                        child.transform.SetParent(captureCam.transform, false);
                        child.layer = ignoreRaycastLayer; 
                        childVolume = child.AddComponent<PostProcessVolume>();
                        var col = child.AddComponent<BoxCollider>();
                        col.isTrigger = true;
                        col.size = Vector3.one * 0.01f;
                        childVolume.isGlobal = false;
                    }
                    
                    if (rootVolume != null) rootVolume.enabled = false;

                    childVolume.enabled = true;

                    var profileClone = Instantiate(sourceVolume.profile);
                    var mb = profileClone.GetSetting<MotionBlur>();
                    if (mb != null) mb.enabled.value = false;

                    childVolume.profile = profileClone;
                    childVolume.weight = sourceVolume.weight;

                    var layer = captureCam.GetComponent<PostProcessLayer>();
                    if (layer != null)
                    {
                        layer.volumeLayer |= (1 << ignoreRaycastLayer);
                        layer.volumeTrigger = captureCam.transform;
                    }
                }

                var sourceAmplifyOcclusion = sourceCam.GetComponent<AmplifyOcclusionEffect>();
                if (amplifyOcclusion != null)
                {
                    if (sourceAmplifyOcclusion != null)
                    { // copy a looooot of parameters from the source to the capturer 😭
                        Debug.Log($"[Re:Fract] Syncing Amplify Occlusion from '{sourceCam.GetInstanceID()}' to Capture Camera.");
                        amplifyOcclusion.enabled = sourceAmplifyOcclusion.enabled;
                        amplifyOcclusion.ApplyMethod = sourceAmplifyOcclusion.ApplyMethod;
                        amplifyOcclusion.SampleCount = sourceAmplifyOcclusion.SampleCount;
                        amplifyOcclusion.PerPixelNormals = sourceAmplifyOcclusion.PerPixelNormals;
                        amplifyOcclusion.Intensity = sourceAmplifyOcclusion.Intensity;
                        amplifyOcclusion.Tint = sourceAmplifyOcclusion.Tint;
                        amplifyOcclusion.Radius = sourceAmplifyOcclusion.Radius;
                        amplifyOcclusion.PowerExponent = sourceAmplifyOcclusion.PowerExponent;
                        amplifyOcclusion.Bias = sourceAmplifyOcclusion.Bias;
                        amplifyOcclusion.Thickness = sourceAmplifyOcclusion.Thickness;
                        amplifyOcclusion.Downsample = sourceAmplifyOcclusion.Downsample;
                        amplifyOcclusion.CacheAware = sourceAmplifyOcclusion.CacheAware;
                        amplifyOcclusion.BlurEnabled = sourceAmplifyOcclusion.BlurEnabled;
                        amplifyOcclusion.BlurRadius = sourceAmplifyOcclusion.BlurRadius;
                        amplifyOcclusion.BlurPasses = sourceAmplifyOcclusion.BlurPasses;
                        amplifyOcclusion.BlurSharpness = sourceAmplifyOcclusion.BlurSharpness;
                        amplifyOcclusion.FadeEnabled = sourceAmplifyOcclusion.FadeEnabled;
                        amplifyOcclusion.FadeStart = sourceAmplifyOcclusion.FadeStart;
                        amplifyOcclusion.FadeLength = sourceAmplifyOcclusion.FadeLength;
                        amplifyOcclusion.FadeToIntensity = sourceAmplifyOcclusion.FadeToIntensity;
                        amplifyOcclusion.FadeToRadius = sourceAmplifyOcclusion.FadeToRadius;
                        amplifyOcclusion.FadeToThickness = sourceAmplifyOcclusion.FadeToThickness;
                        amplifyOcclusion.FadeToTint = sourceAmplifyOcclusion.FadeToTint;
                        amplifyOcclusion.FadeToPowerExponent = sourceAmplifyOcclusion.FadeToPowerExponent;
                        amplifyOcclusion.FilterEnabled = sourceAmplifyOcclusion.FilterEnabled;
                        amplifyOcclusion.FilterDownsample = sourceAmplifyOcclusion.FilterDownsample;
                        amplifyOcclusion.FilterBlending = sourceAmplifyOcclusion.FilterBlending;
                        amplifyOcclusion.FilterResponse = sourceAmplifyOcclusion.FilterResponse;
                        amplifyOcclusion.useMRTBlendingFallback = sourceAmplifyOcclusion.useMRTBlendingFallback;
                    }
                    else
                    {
                        SetAmplifyOcclusionDefaults(amplifyOcclusion);
                    }
                }
            }
            else
            {
                if (rootVolume != null) rootVolume.enabled = false;
                if (childVolume != null) childVolume.enabled = false;
                if (amplifyOcclusion != null) SetAmplifyOcclusionDefaults(amplifyOcclusion);
            }
        }
        
        [HarmonyPostfix]
        public static void Postfix(CameraRenderTask task, Camera __state)
        {
            var sourceCam = __state;
            if (sourceCam == null || sourceCam.targetTexture == null) return;

            if ((_removeAlphaCameras.TryGetValue(sourceCam.targetTexture.GetInstanceID(), out bool removeAlpha) && removeAlpha) || BoundConfig.forceRemoveAlpha.Value)
            {
                try
                {
                    // Access the shared memory buffer where the render result was just written
                    Span<byte> data = RenderingManager.Instance.SharedMemory.AccessData(task.resultData);
                    
                    // Determine alpha offset based on format
                    // Default to RGBA (offset 3)
                    int alphaOffset = 3;
                    
                    // Check for ARGB format (offset 0)
                    string fmt = task.parameters.textureFormat.ToString();
                    if (fmt.IndexOf("ARGB", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        alphaOffset = 0;
                    }

                    // Set alpha to 255 (Opaque)
                    for (int i = alphaOffset; i < data.Length; i += 4)
                    {
                        data[i] = 255;
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[Re:Fract] Failed to remove alpha: {ex}");
                }
            }
        }
    }

    // god this feels so scuffed to me 😭
    [HarmonyPatch(typeof(CameraPostprocessingManager), "UpdatePostProcessing", [typeof(bool), typeof(bool), typeof(bool)])]
    public static class CameraPostProcessingManager_UpdatePostProcessing_Patch
    {
        [HarmonyPostfix]
#pragma warning disable IDE0060 // Remove unused parameter
		public static void Postfix(CameraPostprocessingManager __instance, bool enabled, bool motionBlur, bool screenspaceReflections)
#pragma warning restore IDE0060 // Remove unused parameter
		{
            lastCameraPair.Capture.TryGetTarget(out Camera captureCam);
            lastCameraPair.Source.TryGetTarget(out Camera sourceCam);

            // now clear them because they wont be needed outside of this function :D
            lastCameraPair.Capture.SetTarget(null);
            lastCameraPair.Source.SetTarget(null);

            if (__instance.Camera != null && __instance.Camera == captureCam && captureCam != null && sourceCam != null) // handle it ourselves because the renderer keeps forcing AO on :(
            {
                if (__instance._postProcessing == null)
                {
                    return;
                }

                if (__instance._ao != null)
                {
                    var sourceAmplifyOcclusion = sourceCam.GetComponent<AmplifyOcclusionEffect>();
                    if (sourceAmplifyOcclusion != null)
                    {
                        __instance._ao.enabled = sourceAmplifyOcclusion.enabled;
                    }
                    else
                    {
                        Debug.LogWarning("[Re:Fract] Could not find the source camera's AO, so we'll set it like the vanilla game");
                        __instance._ao.enabled = enabled;
                    } 
                }
            }
        }
    }

    
    private void HandleSetVariable(ReFractCommand command)
    {
        _mainThreadQueue.Enqueue(() => HandleSetVariableInternal(command));
    }

    private void HandleSetVariableInternal(ReFractCommand command)
    {
        DoDebugLog($"[Re:Fract] Received command for RT ID: {command.RenderTextureId}");

        if (command.RenderTextureId == 0)
        {
            Debug.LogWarning("[Re:Fract] ERROR: Command has a zero RenderTextureId. Ignoring.");
            return;
        }

        // Try to resolve the texture immediately to handle RemoveAlpha using the Unity Instance ID
        var rtAsset = RenderingManager.Instance.RenderTextures.GetAsset(command.RenderTextureId);
        if (rtAsset?.Texture != null && command.IsRemoveAlphaCommand)
        {
            int unityId = rtAsset.Texture.GetInstanceID();
            DoDebugLog($"[Re:Fract] Setting RemoveAlpha for Unity Texture {unityId} (Resonite {command.RenderTextureId}) to {command.BoolValue}");
            _removeAlphaCameras[unityId] = command.BoolValue;
        }

        if (!_cameraCache.TryGetValue(command.RenderTextureId, out var cameras) || cameras == null)
        {
            DoDebugLog($"[Re:Fract] Camera for {command.RenderTextureId} not in cache or is null. Searching...");
            
            if (rtAsset?.Texture == null)
            {
                // If texture is missing, we can't do anything yet.
                // If it was an alpha command, we also couldn't set the flag, so we wait.
                if (command.IsRemoveAlphaCommand)
                {
                    StartCoroutine(WaitForCameraAndApply(command));
                }
                return;
            }
            DoDebugLog($"[Re:Fract] Found render texture asset for {command.RenderTextureId}");

            cameras = FindCamerasRenderingTo(rtAsset.Texture);
            if (cameras.Count == 0)
            {
                Debug.LogWarning($"[Re:Fract] ...but no camera was found. Waiting a few frames...");
                StartCoroutine(WaitForCameraAndApply(command));
                return;
            }
            _cameraCache[command.RenderTextureId] = cameras;
            DoDebugLog($"[Re:Fract] Found and cached {cameras.Count} cameras for ID {command.RenderTextureId}");
        }
        else
        {
            DoDebugLog($"[Re:Fract] Using cached cameras for ID {command.RenderTextureId}");
            // Ensure alpha flag is set if we used cache (in case rtAsset lookup failed above but cache exists)
            if (command.IsRemoveAlphaCommand && cameras.Count > 0 && cameras[0].targetTexture != null)
            {
                _removeAlphaCameras[cameras[0].targetTexture.GetInstanceID()] = command.BoolValue;
            }
        }

        cameras.RemoveAll(c => c == null);

        if (cameras.Count == 0)
        {
            Debug.LogWarning($"[Re:Fract] ERROR: All cached cameras for {command.RenderTextureId} were destroyed. Removing from cache.");
            if (rtAsset?.Texture != null)
            {
                _removeAlphaCameras.Remove(rtAsset.Texture.GetInstanceID());
            }
            _cameraCache.Remove(command.RenderTextureId);
            return;
        }

        foreach (var camera in cameras)
        {
            EnsurePostProcessVolume(camera);
            if (!command.IsRemoveAlphaCommand)
            {
                ApplyCommand(camera, command);
            }
        }
    }

    private IEnumerator WaitForCameraAndApply(ReFractCommand command)
    {
        for (int i = 0; i < 5; i++)
            yield return null;

        var rtAsset = RenderingManager.Instance.RenderTextures.GetAsset(command.RenderTextureId);
        if (rtAsset?.Texture == null) yield break;

        // Handle Alpha Command late
        if (command.IsRemoveAlphaCommand)
        {
            _removeAlphaCameras[rtAsset.Texture.GetInstanceID()] = command.BoolValue;
        }

        var cameras = FindCamerasRenderingTo(rtAsset.Texture);
        if (cameras.Count > 0)
        {
            _cameraCache[command.RenderTextureId] = cameras;
            DoDebugLog($"[Re:Fract] Found {cameras.Count} cameras after waiting.");
            foreach (var camera in cameras)
            {
                EnsurePostProcessVolume(camera);
                if (!command.IsRemoveAlphaCommand)
                {
                    ApplyCommand(camera, command);
                }
            }
        }
        else
        {
            Debug.LogWarning($"[Re:Fract] ...still no camera found after waiting.");
        }
    }

    private void EnsurePostProcessVolume(Camera camera)
    {
		var tracker = camera.gameObject.GetComponent<ReFractVolumeTracker>() ?? camera.gameObject.AddComponent<ReFractVolumeTracker>();
		int ignoreRaycastLayer = LayerMask.NameToLayer("Ignore Raycast");

        var layer = camera.gameObject.GetComponent<PostProcessLayer>();
        if (layer != null)
        {
            layer.volumeTrigger = camera.transform;
            int volumeLayerMask = 1 << ignoreRaycastLayer;
            if ((layer.volumeLayer & volumeLayerMask) == 0)
            {
                DoDebugLog($"[Re:Fract] PostProcessLayer volumeLayer mask mismatch. Adding layer {ignoreRaycastLayer} (Ignore Raycast).");
                layer.volumeLayer |= volumeLayerMask;
            }
        }

        var legacyVol = camera.GetComponent<PostProcessVolume>();
        if (legacyVol != null) Destroy(legacyVol);
        var legacyCol = camera.GetComponent<BoxCollider>();
        if (legacyCol != null) Destroy(legacyCol);

        Transform child = camera.transform.Find("ReFract_Volume");
        if (child == null)
        {
            GameObject go = new("ReFract_Volume");
            go.transform.SetParent(camera.transform, false);
            go.layer = ignoreRaycastLayer;
            child = go.transform;
        }

        tracker.VolumeObject = child.gameObject;

        var volume = child.GetComponent<PostProcessVolume>();
        if (volume == null)
        {
            DoDebugLog($"[Re:Fract] Creating PostProcessVolume on child of '{camera.name}'.");
            volume = child.gameObject.AddComponent<PostProcessVolume>();
        }

        volume.isGlobal = false;
        var collider = child.GetComponent<BoxCollider>();
        if (collider == null)
        {
            collider = child.gameObject.AddComponent<BoxCollider>();
            collider.isTrigger = true;
            collider.size = Vector3.one * 0.01f;
        }

        string uniqueName = $"ReFract_Profile_{camera.GetInstanceID()}";
        if (volume.profile == null)
        {
            DoDebugLog($"[Re:Fract] PostProcessVolume on '{camera.name}' has no profile. Creating one and adding all settings.");
            var newProfile = ScriptableObject.CreateInstance<PostProcessProfile>();
            newProfile.name = uniqueName;
            volume.profile = newProfile;
            foreach (var type in TypeLookups.Values)
            {
                if (typeof(PostProcessEffectSettings).IsAssignableFrom(type))
                {
                    DoDebugLog($"[Re:Fract] Adding setting '{type.Name}' to new profile.");
                    volume.profile.AddSettings(type);
                }
            }
        }
        else if (volume.profile.name != uniqueName)
        {
            DoDebugLog($"[Re:Fract] Ensuring unique profile for '{camera.name}'.");
            var newProfile = Instantiate(volume.profile);
            newProfile.name = uniqueName;
            volume.profile = newProfile;
            
            foreach (var type in TypeLookups.Values)
            {
                if (typeof(PostProcessEffectSettings).IsAssignableFrom(type) && !newProfile.HasSettings(type))
                {
                    newProfile.AddSettings(type);
                }
            }
        }

        if (volume.profile.TryGetSettings(out ColorGrading cg))
        {
            cg.gradingMode.value = GradingMode.HighDefinitionRange;
            cg.gradingMode.overrideState = true;
        }
    }

    private void ApplyCommand(Camera camera, ReFractCommand command)
    {
        DoDebugLog($"[Re:Fract] Searching for component '{command.ComponentName}' on camera '{camera.name}'");

        object target = null;
        if (!TypeLookups.TryGetValue(command.ComponentName, out Type type))
        {
            Debug.LogWarning($"[Re:Fract] Unsupported Type {command.ComponentName}");
            return;
        }

        if (typeof(PostProcessEffectSettings).IsAssignableFrom(type))
        {
            var volume = camera.GetComponentInChildren<PostProcessVolume>();
            if (volume != null && volume.profile != null)
            {
                foreach (var setting in volume.profile.settings)
                {
                    if (setting.GetType() == type)
                    {
                        target = setting;
                        break;
                    }
                }
                target ??= volume.profile.AddSettings(type);
            }
        }
        else
        {
            target = camera.GetComponent(type);
        }

        if (target == null)
        {
            Debug.LogWarning($"[Re:Fract] ERROR: Camera '{camera.name}' does not have or could not create component '{command.ComponentName}'");
            return;
        }
        DoDebugLog($"[Re:Fract] Found target '{command.ComponentName}'");

        object value = GetValueFromCommand(command);
        var compType = target.GetType();
        
        if (command.ParameterName.EndsWith("!"))
        {
            string propName = command.ParameterName.Substring(0, command.ParameterName.Length - 1);
            DoDebugLog($"[Re:Fract] Attempting to set property '{propName}' on '{command.ComponentName} ({compType.FullName})' to value '{value}'");

            var directPropSetter = Introspection.GetPropSetter(compType, propName);
            if (directPropSetter != null)
            {
                directPropSetter(target, value);
                DoDebugLog($"[Re:Fract] SUCCESS: Set property '{propName}'.");
            }
            else
            {
                Debug.LogWarning($"[Re:Fract] ERROR: Could not find writable property '{propName}' on component '{command.ComponentName}'");
            }
            return;
        }

        DoDebugLog($"[Re:Fract] Attempting to set '{command.ParameterName}' on '{command.ComponentName} ({compType.FullName})' to value '{value}'");

        var field = compType.GetField(command.ParameterName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field != null && typeof(ParameterOverride).IsAssignableFrom(field.FieldType))
        {
            var fieldValue = field.GetValue(target); 
            if (fieldValue != null)
            {
                var paramType = fieldValue.GetType();
                bool valueSet = false;

                var valueField = paramType.GetField("value", BindingFlags.Instance | BindingFlags.Public);
                if (valueField != null)
                {
                    try
                    {
                        valueField.SetValue(fieldValue, value);
                        DoDebugLog($"[Re:Fract] Set 'value' field on ParameterOverride '{command.ParameterName}'.");
                        valueSet = true;
                    }
                    catch (Exception ex) { Debug.LogWarning($"[Re:Fract] Failed to set ParameterOverride field value: {ex}"); }
                }

                if (!valueSet)
                {
                    var valueProp = paramType.GetProperty("value");
                    if (valueProp != null && valueProp.CanWrite)
                    {
                        try
                        {
                            valueProp.SetValue(fieldValue, value);
                            DoDebugLog($"[Re:Fract] Set 'value' property on ParameterOverride '{command.ParameterName}'.");
                            valueSet = true;
                        }
                        catch (Exception ex) { Debug.LogWarning($"[Re:Fract] Failed to set ParameterOverride property value: {ex}"); }
                    }
                }
        
                if (valueSet)
                {
                    var overrideStateField = paramType.GetField("overrideState", BindingFlags.Instance | BindingFlags.Public);
                    if (overrideStateField != null)
                    {
                        overrideStateField.SetValue(fieldValue, true);
                        DoDebugLog($"[Re:Fract] SUCCESS: Activated override for '{command.ParameterName}'.");
                    }
                    else
                    {
                        Debug.LogWarning($"[Re:Fract] Could not find 'overrideState' field on '{paramType.Name}'. The setting may not apply visually.");
                    }
                    return;
                }
            }
        }

        var propSetter = Introspection.GetPropSetter(compType, command.ParameterName);
        if (propSetter != null)
        {
            propSetter(target, value);
            DoDebugLog($"[Re:Fract] SUCCESS: Set property '{command.ParameterName}'.");
            return;
        }

        var fieldSetter = Introspection.GetFieldSetter(compType, command.ParameterName);
        if (fieldSetter != null)
        {
            fieldSetter(ref target, value);
            DoDebugLog($"[Re:Fract] SUCCESS: Set field '{command.ParameterName}'.");
            return;
        }

        Debug.LogWarning($"[Re:Fract] ERROR: Could not find writable property or field '{command.ParameterName}' on component '{command.ComponentName}'");
    }

    private static object GetValueFromCommand(ReFractCommand command)
    {
		return command.ValueType switch
		{
			ReFractCommandValueType.Int => command.IntValue,
			ReFractCommandValueType.Float => command.FloatValue,
			ReFractCommandValueType.Bool => command.BoolValue,
			ReFractCommandValueType.Color => new Color(command.ColorValue.r, command.ColorValue.g, command.ColorValue.b, command.ColorValue.a),
			ReFractCommandValueType.Vector2 => new Vector2(command.Vector2Value.x, command.Vector2Value.y),
			ReFractCommandValueType.Vector4 => new Vector4(command.Vector4Value.x, command.Vector4Value.y, command.Vector4Value.z, command.Vector4Value.w),
			ReFractCommandValueType.String => command.StringValue,
			_ => throw new ArgumentOutOfRangeException(),
		};
	}

    private static List<UnityEngine.Camera> FindCamerasRenderingTo(RenderTexture target)
    {
        DoDebugLog($"[Re:Fract] Searching for RenderTexture {(target ? target.name : "NULL TARGET")} @ {(target ? target.GetInstanceID() : "N/A")}");
        Camera[] allCameras = FindObjectsOfType<Camera>();
        List<UnityEngine.Camera> foundCameras = [];

        foreach (Camera cam in allCameras)
        {
            DoDebugLog($"[Re:Fract] Camera {cam.name} @ {cam.GetInstanceID()} --> {(cam.targetTexture ? cam.targetTexture.name : "NULL TARGET")} @ {(cam.targetTexture ? cam.targetTexture.GetInstanceID() : "N/A")}...");
            if (cam.targetTexture == target)
            {
                foundCameras.Add(cam);
            }
        }

        if (foundCameras.Count == 0) Debug.LogWarning("[Re:Fract] No camera found rendering to the specified RenderTexture.");
        return foundCameras;
    }
}
