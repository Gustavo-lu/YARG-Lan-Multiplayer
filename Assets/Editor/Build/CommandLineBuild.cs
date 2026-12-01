using System;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Editor.Build
{
    /// <summary>
    /// Entry points for build-windows.bat (and BuildLinux for a Linux build):
    /// Unity -batchmode -executeMethod Editor.Build.CommandLineBuild.BuildWindows -output path\YARG.exe
    /// </summary>
    public static class CommandLineBuild
    {
        public static void BuildWindows() => Build(BuildTarget.StandaloneWindows64, "Build/YARG-LAN/YARG.exe");

        public static void BuildLinux() => Build(BuildTarget.StandaloneLinux64, "Build/YARG-LAN-Linux/YARG.x86_64");

        private static void Build(BuildTarget target, string defaultOutput)
        {
            // -scriptsOnly patches the code of an existing build (much faster, assets untouched)
            bool scriptsOnly = Array.IndexOf(Environment.GetCommandLineArgs(), "-scriptsOnly") >= 0;

            // Addressables build for the ACTIVE target: without this switch the bundles (and their shaders) are the other OS's
            if (!EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Standalone, target))
            {
                Debug.LogError($"Could not switch the active build target to {target}");
                EditorApplication.Exit(1);
                return;
            }

            // This project has "build addressables with player" off, so do it first or the game has no assets
            var addressablesResult = new AddressablesPlayerBuildResult();
            if (!scriptsOnly) AddressableAssetSettings.BuildPlayerContent(out addressablesResult);
            if (!string.IsNullOrEmpty(addressablesResult.Error))
            {
                Debug.LogError($"Addressables build failed: {addressablesResult.Error}");
                EditorApplication.Exit(1);
                return;
            }

            var options = new BuildPlayerOptions
            {
                scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray(),
                locationPathName = GetArg("-output") ?? defaultOutput,
                target = target,
                targetGroup = BuildTargetGroup.Standalone,
                options = scriptsOnly ? BuildOptions.BuildScriptsOnly : BuildOptions.None,
            };

            var report = BuildPipeline.BuildPlayer(options);
            Debug.Log($"Build result: {report.summary.result}, {report.summary.totalErrors} errors");
            EditorApplication.Exit(report.summary.result == BuildResult.Succeeded ? 0 : 1);
        }

        private static string GetArg(string name)
        {
            var args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
    }
}
