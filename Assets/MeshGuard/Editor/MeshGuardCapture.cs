using System;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace MoJianGuan
{
    internal sealed class VisualFrame
    {
        public Color32[] rgb, normal, depth, wire;
    }

    internal static class MeshGuardCapture
    {
        internal const int Size = 192;
        internal const int ViewCount = 8;
        private static readonly int Channel = Shader.PropertyToID("_MeshGuardChannel");
        private static readonly Color Background = new Color(0.14f, 0.17f, 0.21f, 0);

        internal static Bounds GetBounds(GameObject instance)
        {
            var renderers = instance.GetComponentsInChildren<MeshRenderer>().Where(renderer => renderer.enabled).ToArray();
            if (renderers.Length == 0)
                throw new ArgumentException("找不到启用的静态网格渲染器。");
            Bounds bounds = renderers[0].bounds;
            foreach (var renderer in renderers) bounds.Encapsulate(renderer.bounds);
            if (bounds.extents.magnitude < 0.0001f)
                throw new ArgumentException("模型尺寸过小或为空。");
            return bounds;
        }

        internal static VisualFrame[] Capture(GameObject model, Bounds bounds, int count, bool diagnostics)
        {
            if (GraphicsSettings.currentRenderPipeline != null)
                throw new InvalidOperationException("视觉质检当前使用 Unity 内置渲染管线。");
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                throw new InvalidOperationException("离屏渲染需要可用的图形设备。批处理启动时请去掉 -nographics。");
            var shader = Shader.Find("Hidden/MeshGuard/Diagnostic");
            if (shader == null || !shader.isSupported)
                throw new InvalidOperationException("诊断着色器无法在当前图形设备上运行。");

            var scene = model.scene;
            var rig = new GameObject("MeshGuard Capture Rig");
            SceneManager.MoveGameObjectToScene(rig, scene);
            var camera = rig.AddComponent<Camera>();
            camera.scene = scene;
            camera.enabled = false;
            camera.orthographic = true;
            camera.aspect = 1;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.renderingPath = RenderingPath.Forward;
            camera.allowMSAA = false;
            camera.allowHDR = false;
            camera.useOcclusionCulling = false;
            float radius = bounds.extents.magnitude;
            camera.orthographicSize = radius * 1.1f;
            camera.nearClipPlane = radius * 1.4f;
            camera.farClipPlane = radius * 4.6f;
            AddLight(scene, rig.transform, Quaternion.Euler(40, 135, 0), 1.15f);
            AddLight(scene, rig.transform, Quaternion.Euler(28, -48, 0), 0.55f);

            var previousTarget = RenderTexture.active;
            bool previousWire = GL.wireframe;
            float previousChannel = Shader.GetGlobalFloat(Channel);
            var target = RenderTexture.GetTemporary(Size, Size, 24, RenderTextureFormat.ARGB32,
                RenderTextureReadWrite.Default, 1);
            var texture = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
            camera.targetTexture = target;
            try
            {
                var frames = new VisualFrame[count];
                for (int index = 0; index < count; index++)
                {
                    var orbit = index < 6 ? Quaternion.Euler(14, index * 60, 0) :
                        Quaternion.Euler(index == 6 ? 66 : -62, 25, 0);
                    camera.transform.position = bounds.center + orbit * Vector3.back * (radius * 3);
                    camera.transform.LookAt(bounds.center);
                    var frame = new VisualFrame
                    {
                        rgb = Render(camera, null, 0, false, target, texture),
                        depth = Render(camera, shader, 1, false, target, texture)
                    };
                    if (diagnostics)
                    {
                        frame.normal = Render(camera, shader, 0, false, target, texture);
                        frame.wire = Render(camera, shader, 2, true, target, texture);
                    }
                    frames[index] = frame;
                }
                return frames;
            }
            finally
            {
                camera.targetTexture = null;
                RenderTexture.active = previousTarget;
                GL.wireframe = previousWire;
                Shader.SetGlobalFloat(Channel, previousChannel);
                RenderTexture.ReleaseTemporary(target);
                UnityEngine.Object.DestroyImmediate(texture);
                UnityEngine.Object.DestroyImmediate(rig);
            }
        }

        private static void AddLight(Scene scene, Transform parent, Quaternion rotation, float intensity)
        {
            var obj = new GameObject("MeshGuard Light");
            SceneManager.MoveGameObjectToScene(obj, scene);
            obj.transform.SetParent(parent, false);
            obj.transform.rotation = rotation;
            var light = obj.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = intensity;
            light.shadows = LightShadows.None;
        }

        private static Color32[] Render(Camera camera, Shader replacement, float channel, bool wire,
            RenderTexture target, Texture2D texture)
        {
            camera.backgroundColor = replacement == null ? Background : Color.clear;
            GL.wireframe = wire;
            Shader.SetGlobalFloat(Channel, channel);
            if (replacement == null) camera.Render();
            else camera.RenderWithShader(replacement, "");
            RenderTexture.active = target;
            texture.ReadPixels(new Rect(0, 0, Size, Size), 0, 0, false);
            return texture.GetPixels32();
        }
    }
}
