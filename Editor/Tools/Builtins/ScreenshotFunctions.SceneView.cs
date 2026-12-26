// Copyright (C) KitWright. Licensed under MIT.
using System;

using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.Tools.Builtins
{
    internal static partial class ScreenshotFunctions
    {
        [Description("Screenshot the Scene View camera. Base64 PNG, or a path with save_to_file.")]
        [ReadOnlyTool]
        public static string CaptureSceneView(
            [ToolParam("64-4096. Only one side: the other follows the view's aspect. Neither: the view's size, longest side capped " +
                       "at the MCP Settings size (512).", Required = false)] int width = 0,
            [ToolParam("64-4096.", Required = false)] int height = 0,
            [ToolParam(SaveToFileParamDescription, Required = false)] bool save_to_file = false,
            [ToolParam(OutputPathParamDescription, Required = false)] string output_path = null)
        {
            var sceneView = SceneView.lastActiveSceneView;
            if (sceneView == null)
                return ToolResultFormatter.Error("SCENE_VIEW_NOT_OPEN", new { hint = "Open a Scene View window first." });

            TryRepaintNow(sceneView);
            var camera = sceneView.camera;
            if (camera == null)
                return ToolResultFormatter.Error("SCENE_VIEW_CAMERA_UNAVAILABLE");

            if ((width > 0) != (height > 0))
            {
                ResolveCaptureSize(ref width, ref height, camera.pixelWidth, camera.pixelHeight);
            }
            else if (width <= 0)
            {
                width = Mathf.RoundToInt(camera.pixelWidth);
                height = Mathf.RoundToInt(camera.pixelHeight);

                var cap = ResolveDefaultScreenshotSize();
                var longest = Mathf.Max(width, height);
                if (cap > 0 && longest > cap)
                {
                    var scale = cap / (float)longest;
                    width = Mathf.RoundToInt(width * scale);
                    height = Mathf.RoundToInt(height * scale);
                }
            }

            width = Mathf.Clamp(width, 64, 4096);
            height = Mathf.Clamp(height, 64, 4096);

            try
            {
                return FinishCapture(CaptureFromCameraPngBytes(camera, width, height), save_to_file, output_path, "scene-view");
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Error("SCREENSHOT_CAPTURE_FAILED", new { message = ex.Message });
            }
        }
    }
}
