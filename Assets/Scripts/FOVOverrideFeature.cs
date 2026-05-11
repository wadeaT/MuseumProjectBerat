using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

/// <summary>
/// URP Renderer Feature that overrides the camera FOV inside the render pipeline.
/// This runs after XR sets its projection matrices, so it actually sticks.
///
/// HOW TO ACTIVATE:
///   1. In Project, find your URP Renderer asset (usually in Settings/ folder,
///      named something like "Mobile_Renderer" or "URP-Renderer")
///   2. Select it → Inspector → Add Renderer Feature → FOV Override Feature
///   3. Set Target FOV to desired value
///   Works both in Editor and on headset builds.
/// </summary>
public class FOVOverrideFeature : ScriptableRendererFeature
{
    [System.Serializable]
    public class FOVSettings
    {
        [Range(60f, 130f)]
        public float targetFOV = 110f;
    }

    public FOVSettings settings = new FOVSettings();
    private FOVOverridePass fovPass;

    public override void Create()
    {
        fovPass = new FOVOverridePass(settings)
        {
            // Run before anything is drawn so all geometry uses the new matrix
            renderPassEvent = RenderPassEvent.BeforeRenderingOpaques
        };
    }

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        // Only apply to the game camera, not reflection probes etc.
        if (renderingData.cameraData.cameraType != CameraType.Game &&
            renderingData.cameraData.cameraType != CameraType.VR)
            return;

        renderer.EnqueuePass(fovPass);
    }

    // -------------------------------------------------------------------------

    class FOVOverridePass : ScriptableRenderPass
    {
        readonly FOVSettings settings;

        public FOVOverridePass(FOVSettings settings)
        {
            this.settings = settings;
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            Camera cam = renderingData.cameraData.camera;

            float near   = cam.nearClipPlane;
            float far    = cam.farClipPlane;
            float aspect = (float)renderingData.cameraData.cameraTargetDescriptor.width /
                           renderingData.cameraData.cameraTargetDescriptor.height;

            // Build the new projection matrix
            Matrix4x4 proj = Matrix4x4.Perspective(settings.targetFOV, aspect, near, far);

            // URP/XR requires GPU-space projection (handles reversed-Z on some platforms)
            bool renderIntoTexture = renderingData.cameraData.xr.enabled;
            Matrix4x4 gpuProj = GL.GetGPUProjectionMatrix(proj, renderIntoTexture);

            // Get the current view matrix (works for both XR eye and non-XR)
            Matrix4x4 view = renderingData.cameraData.GetViewMatrix();

            CommandBuffer cmd = CommandBufferPool.Get("FOV Override");
            cmd.SetViewProjectionMatrices(view, gpuProj);
            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }
    }
}
