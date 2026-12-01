using UnityEditor;
using UnityEngine;

namespace Editor
{
    /// <summary>The LAN band stage model: legacy looping animation, no lights or cameras from Blender.</summary>
    public class LanStagePostprocessor : AssetPostprocessor
    {
        private bool IsStage => assetPath.Contains("/LanStage/");

        private void OnPreprocessModel()
        {
            if (!IsStage) return;

            var importer = (ModelImporter) assetImporter;
            importer.animationType = ModelImporterAnimationType.Legacy;
            importer.importLights = false;
            importer.importCameras = false;
        }

        private void OnPreprocessAnimation()
        {
            if (!IsStage) return;

            var importer = (ModelImporter) assetImporter;
            var clips = importer.defaultClipAnimations;
            foreach (var clip in clips)
            {
                clip.loopTime = true;
                clip.wrapMode = WrapMode.Loop;
            }
            importer.clipAnimations = clips;
        }
    }
}
