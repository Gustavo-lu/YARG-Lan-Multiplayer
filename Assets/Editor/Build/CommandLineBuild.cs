using System;
using System.Linq;
using UnityEditor;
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
            // This project has "build addressables with player" off, so do it first or the game has no assets
            AddressableAssetSettings.BuildPlayerContent(out var addressablesResult);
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
                options = BuildOptions.None,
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
