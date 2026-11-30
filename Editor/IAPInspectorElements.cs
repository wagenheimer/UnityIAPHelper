using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using UnityEditor;

using UnityEngine;
using UnityEngine.UIElements;

namespace Wagenheimer.IAPHelper.Editor
{
    /// <summary>A "label ........ badge" row whose badge can be re-evaluated as the inspected object changes.</summary>
    internal sealed class IAPStatusRow : VisualElement
    {
        private readonly bool _required;
        private Label _badge;

        public IAPStatusRow(string label, bool required, string tooltipText = null)
        {
            _required = required;
            style.flexDirection = FlexDirection.Row;
            style.justifyContent = Justify.SpaceBetween;
            style.alignItems = Align.Center;
            style.marginBottom = 2;
            tooltip = tooltipText;
            Add(new Label(label + (required ? "" : "  (optional)")) { style = { fontSize = 11 } });
        }

        public void Set(bool ok, string okText = "✓ Bound", string missingText = null)
        {
            _badge?.RemoveFromHierarchy();
            var text = ok ? okText : missingText ?? (_required ? "✕ Missing" : "– Unset");
            _badge = IAPHelperUIStyle.CreateBadge(text, ok ? "pass" : _required ? "fail" : "info");
            Add(_badge);
        }
    }

    /// <summary>
    /// Shows what a text field that may hold a localization term key will display: the I2 translation per language
    /// (current language first) when the key is an I2 term, or a note that the text is shown as typed.
    /// </summary>
    internal sealed class IAPTermPreview : VisualElement
    {
        private readonly Action<string> _useTerm;
        private readonly string _suggestedTerm;

        /// <param name="suggestedTerm">An I2 term offered with a "use it" button when the current text is not a term.</param>
        /// <param name="useTerm">Writes the suggested term into the inspected field.</param>
        public IAPTermPreview(string suggestedTerm = null, Action<string> useTerm = null)
        {
            _suggestedTerm = suggestedTerm;
            _useTerm = useTerm;
            style.marginTop = 4;
        }

        public void Refresh(string key)
        {
            Clear();

            if (string.IsNullOrEmpty(key))
            {
                Add(IAPHelperUIStyle.CreateCallout("Empty: the label keeps whatever text it already has.", "warn"));
                return;
            }

            if (!IAPLocalization.IsAvailable)
            {
                Add(IAPHelperUIStyle.CreateCallout(
                    $"Shown as typed: \"{key}\". I2 Localization is not installed; a BaseIAPForm.LocalizationResolver set at runtime " +
                    "can still translate it as a key.", "info"));
                return;
            }

            var translations = IAPLocalization.GetTranslations(key);
            if (translations.Count == 0)
            {
                Add(IAPHelperUIStyle.CreateCallout(
                    $"Not an I2 term: shown as typed (\"{key}\") in every language. Type an I2 term key here to localize it.", "warn"));

                if (_useTerm != null && !string.IsNullOrEmpty(_suggestedTerm) && _suggestedTerm != key && IAPLocalization.TermExists(_suggestedTerm))
                {
                    var use = new Button(() => _useTerm(_suggestedTerm)) { style = { alignSelf = Align.FlexStart, marginTop = 2 } };
                    IAPHelperUIStyle.ApplyIconText(use, $"🌐 Use I2 term \"{_suggestedTerm}\"");
                    use.AddToClassList("iap-toolbar-btn");
                    Add(use);
                }

                return;
            }

            var current = IAPLocalization.CurrentLanguage;
            Add(IAPHelperUIStyle.CreateCallout($"I2 term \"{key}\": translated at runtime into the player's language.", "pass"));

            var table = new VisualElement();
            table.AddToClassList("iap-code-box");
            foreach (var (language, text) in translations.OrderByDescending(t => t.Language == current))
            {
                var row = new VisualElement { style = { flexDirection = FlexDirection.Row } };
                var name = new Label(language) { style = { minWidth = 90, unityFontStyleAndWeight = language == current ? FontStyle.Bold : FontStyle.Normal } };
                var value = string.IsNullOrEmpty(text)
                    ? new Label("(missing: falls back to I2's missing-translation rule)") { style = { color = new Color(0.9f, 0.6f, 0.2f) } }
                    : new Label(text);
                value.style.whiteSpace = WhiteSpace.Normal;
                value.style.flexShrink = 1;
                row.Add(name);
                row.Add(value);
                table.Add(row);
            }

            Add(table);
        }
    }

    /// <summary>
    /// The product catalog the inspectors validate against: the IAPHelper in an open scene, otherwise the first
    /// project prefab holding one (the usual "Main"/bootstrap prefab), so a form prefab opened on its own still
    /// sees the catalog. The prefab scan is cached until <see cref="Invalidate"/>.
    /// </summary>
    internal static class IAPCatalogLookup
    {
        private static IAPHelper _cachedPrefabHelper;
        private static bool _scanned;

        public static void Invalidate()
        {
            _scanned = false;
            _cachedPrefabHelper = null;
        }

        /// <summary>The helper whose catalog applies, and a short description of where it lives (null when none).</summary>
        public static IAPHelper Find(out string location)
        {
#if UNITY_2022_2_OR_NEWER
            var inScene = UnityEngine.Object.FindAnyObjectByType<IAPHelper>(FindObjectsInactive.Include);
#else
            var inScene = UnityEngine.Object.FindObjectOfType<IAPHelper>(true);
#endif
            if (inScene != null)
            {
                location = $"scene \"{inScene.gameObject.scene.name}\" ({inScene.name})";
                return inScene;
            }

            if (!_scanned)
            {
                _scanned = true;
                _cachedPrefabHelper = ScanPrefabs();
            }

            location = _cachedPrefabHelper != null ? $"prefab {AssetDatabase.GetAssetPath(_cachedPrefabHelper)}" : null;
            return _cachedPrefabHelper;
        }

        public static ProductConfig FindProduct(string productId, out IAPHelper helper, out string location)
        {
            helper = Find(out location);
            return helper?.products?.FirstOrDefault(p => p != null && p.id == productId);
        }

        private static IAPHelper ScanPrefabs()
        {
            var scriptGuid = AssetDatabase.FindAssets("t:MonoScript IAPHelper")
                .FirstOrDefault(g => AssetDatabase.LoadAssetAtPath<MonoScript>(AssetDatabase.GUIDToAssetPath(g))?.GetClass() == typeof(IAPHelper));
            if (scriptGuid == null) return null;

            foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                string text;
                try
                {
                    text = File.ReadAllText(path);
                }
                catch
                {
                    continue;
                }

                if (!text.Contains(scriptGuid)) continue;

                var helper = AssetDatabase.LoadAssetAtPath<GameObject>(path)?.GetComponentInChildren<IAPHelper>(true);
                if (helper != null) return helper;
            }

            return null;
        }
    }

    internal static class IAPInspectorUtil
    {
        /// <summary>
        /// A card shown only in Play Mode. <paramref name="stateKey"/> is polled twice a second and the card is rebuilt
        /// only when it changes, so its buttons are not recreated under the mouse.
        /// </summary>
        public static VisualElement CreateRuntimeCard(VisualElement root, string subtitle, Func<string> stateKey, Action<VisualElement> fill)
        {
            var card = IAPHelperUIStyle.CreateCard("▶ Runtime (Play Mode)", subtitle);
            var body = new VisualElement();
            card.Add(body);
            string lastKey = null;

            void Refresh()
            {
                var key = EditorApplication.isPlaying ? "play|" + stateKey() : "edit";
                if (key == lastKey) return;
                lastKey = key;

                body.Clear();
                if (!EditorApplication.isPlaying)
                {
                    body.Add(new Label("Enter Play Mode to see the live store state and test this component.") { style = { whiteSpace = WhiteSpace.Normal, opacity = 0.7f } });
                    return;
                }

                fill(body);
            }

            Refresh();
            root.schedule.Execute(Refresh).Every(500);
            return card;
        }

        public static VisualElement KeyValue(string key, string value, string severity = null)
        {
            var row = new VisualElement { style = { flexDirection = FlexDirection.Row, justifyContent = Justify.SpaceBetween, marginBottom = 2 } };
            row.Add(new Label(key) { style = { fontSize = 11 } });
            row.Add(severity != null ? IAPHelperUIStyle.CreateBadge(value, severity) : new Label(value) { style = { fontSize = 11 } });
            return row;
        }

        public static Button ToolbarButton(string text, Action onClick)
        {
            var button = new Button(onClick) { style = { alignSelf = Align.FlexStart, marginTop = 4 } };
            IAPHelperUIStyle.ApplyIconText(button, text);
            button.AddToClassList("iap-toolbar-btn");
            return button;
        }

        /// <summary>Persistent OnClick calls on a button (runs in addition to anything a component adds at runtime).</summary>
        public static int PersistentClickCount(UnityEngine.UI.Button button) =>
            button != null ? button.onClick.GetPersistentEventCount() : 0;

        public static string PlatformLabel(BuildTarget target) => target switch
        {
            BuildTarget.iOS => "iOS",
            BuildTarget.StandaloneOSX => "macOS",
            BuildTarget.Android => "Android",
            _ => target.ToString()
        };

        public static IEnumerable<string> Lines(params string[] lines) => lines.Where(l => !string.IsNullOrEmpty(l));
    }
}
