using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using UnityEditor;

using UnityEngine;

namespace Wagenheimer.IAPHelper.Editor
{
    /// <summary>
    /// Finds what is left of Unity's Codeless IAP (IAPButton, IAPListener, CodelessIAPStoreListener) in a project
    /// that uses IAP Helper. Codeless auto-initialization starts a second store connection next to IAPHelper's,
    /// and the Codeless API is obsolete in IAP v5 (one CS0618 warning per use). The auto-initialization flag is
    /// switched off automatically once nothing in the project uses Codeless any more; the code and prefabs are
    /// reported in the Setup Audit because they need a decision (their purchase flow moves to IAPHelper).
    /// </summary>
    [InitializeOnLoad]
    internal static class IAPLegacyCodelessCheck
    {
        internal const string CatalogPath = "Assets/Resources/IAPProductCatalog.json";
        private const string MenuPath = "Tools/Wagenheimer/IAP Helper/Disable Codeless Auto-Initialization";
        private const string SessionKey = "Wagenheimer.IAPHelper.CodelessAutoInitChecked";

        private static readonly Regex AutoInitOn = new Regex(
            "\"enableCodelessAutoInitialization\"\\s*:\\s*true", RegexOptions.CultureInvariant);

        // Codeless types used from code: the obsolete API IAPHelper replaces.
        private static readonly Regex CodelessApi = new Regex(
            @"\b(?:IAPButton|IAPListener|CodelessIAPStoreListener)\b", RegexOptions.CultureInvariant);

        private static readonly string[] CodelessComponents =
            { "UnityEngine.Purchasing.IAPButton", "UnityEngine.Purchasing.IAPListener" };

        static IAPLegacyCodelessCheck()
        {
            // Once per editor session, after the first domain reload settles.
            if (SessionState.GetBool(SessionKey, false)) return;
            SessionState.SetBool(SessionKey, true);
            EditorApplication.delayCall += AutoDisableWhenUnused;
        }

        internal static bool IsAutoInitEnabled() =>
            File.Exists(CatalogPath) && AutoInitOn.IsMatch(SafeRead(CatalogPath));

        /// <summary>Scripts under Assets/ that still use the Codeless API, IAPHelper's own package excluded.</summary>
        internal static List<string> FindCodelessScripts(IEnumerable<string> csFiles) =>
            csFiles.Where(path => CodelessApi.IsMatch(SafeRead(path)))
                .Select(ToAssetPath)
                .ToList();

        /// <summary>Prefabs and scenes under Assets/ holding an IAPButton or IAPListener component.</summary>
        internal static List<string> FindCodelessComponentAssets()
        {
            var guids = CodelessScriptGuids();
            if (guids.Count == 0) return new List<string>();

            return AssetDatabase.FindAssets("t:Prefab t:Scene", new[] { "Assets" })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Distinct()
                .Where(path =>
                {
                    var text = SafeRead(path);
                    return guids.Any(guid => text.Contains("guid: " + guid));
                })
                .ToList();
        }

        [MenuItem(MenuPath, priority = 24)]
        private static void MenuDisable()
        {
            if (!IsAutoInitEnabled())
            {
                EditorUtility.DisplayDialog("IAP Helper", "Codeless auto-initialization is already off (or there is no " + CatalogPath + ").", "OK");
                return;
            }

            if (!EditorUtility.DisplayDialog("Disable Codeless Auto-Initialization",
                    "Unity's Codeless IAP starts its own store connection next to IAPHelper's. Turning it off leaves " +
                    "IAPHelper as the only one.\n\nIAPButton / IAPListener components left in the project stop working " +
                    "(the Setup Audit lists them).", "Disable", "Cancel"))
                return;

            Disable();
        }

        /// <summary>Sets enableCodelessAutoInitialization to false in the product catalog. Returns true when it changed.</summary>
        internal static bool Disable()
        {
            if (!IsAutoInitEnabled()) return false;

            try
            {
                var text = File.ReadAllText(CatalogPath);
                File.WriteAllText(CatalogPath, AutoInitOn.Replace(text, "\"enableCodelessAutoInitialization\":false"));
                AssetDatabase.ImportAsset(CatalogPath);
                Debug.Log($"[IAPHelper] Turned off Codeless IAP auto-initialization in {CatalogPath}: IAPHelper is the only store connection now.");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[IAPHelper] Could not update {CatalogPath}: {ex.Message}");
                return false;
            }
        }

        // Safe to do unasked only when nothing still relies on Codeless; otherwise the audit reports it.
        private static void AutoDisableWhenUnused()
        {
            if (!IsAutoInitEnabled()) return;

            var scripts = SafeScripts();
            if (FindCodelessScripts(scripts).Count > 0 || FindCodelessComponentAssets().Count > 0)
            {
                Debug.LogWarning("[IAPHelper] Unity's Codeless IAP still auto-initializes next to IAPHelper and the project uses " +
                                 "IAPButton/CodelessIAPStoreListener. See Tools > Wagenheimer > IAP Helper > Verify Setup.");
                return;
            }

            Disable();
        }

        private static List<string> CodelessScriptGuids()
        {
            var guids = new List<string>();
            foreach (var guid in AssetDatabase.FindAssets("t:MonoScript IAP"))
            {
                var script = AssetDatabase.LoadAssetAtPath<MonoScript>(AssetDatabase.GUIDToAssetPath(guid));
                var type = script != null ? script.GetClass() : null;
                if (type != null && CodelessComponents.Contains(type.FullName)) guids.Add(guid);
            }

            return guids;
        }

        private static List<string> SafeScripts()
        {
            try
            {
                return Directory.GetFiles(Application.dataPath, "*.cs", SearchOption.AllDirectories).ToList();
            }
            catch (Exception)
            {
                return new List<string>();
            }
        }

        private static string ToAssetPath(string fullPath)
        {
            var normalized = fullPath.Replace('\\', '/');
            var data = Application.dataPath.Replace('\\', '/');
            return normalized.StartsWith(data, StringComparison.OrdinalIgnoreCase)
                ? "Assets" + normalized.Substring(data.Length)
                : normalized;
        }

        private static string SafeRead(string path)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
    }
}
