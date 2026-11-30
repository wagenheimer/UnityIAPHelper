using UnityEditor;
using UnityEditor.UIElements;

using UnityEngine.UIElements;

// The namespaced type, not the global alias: the editor then covers both (editorForChildClasses).
using RestoreButton = Wagenheimer.IAPHelper.UI.IAPRestoreButton;

namespace Wagenheimer.IAPHelper.Editor
{
    /// <summary>
    /// UI Toolkit Inspector for <see cref="Wagenheimer.IAPHelper.UI.IAPRestoreButton"/>: per-platform visibility table
    /// for the chosen mode (with the active build target highlighted), binding status, the I2 terms of the messages
    /// it sends, and a Play Mode test restore.
    /// </summary>
    [CustomEditor(typeof(RestoreButton), true)]
    public class IAPRestoreButtonEditor : UnityEditor.Editor
    {
        // Terms IAPRestoreButton passes to onRestoreFailed (an English fallback is used when they are missing).
        private static readonly (string Term, string When)[] MessageTerms =
        {
            ("iapnotready", "the store could not connect"),
            ("restorefailed", "the store reported an error without a message"),
        };

        private RestoreButton Comp => (RestoreButton)target;

        public override VisualElement CreateInspectorGUI()
        {
            var root = new VisualElement();
            IAPHelperUIStyle.Apply(root);

            root.Add(BuildVisibilityCard(root));
            root.Add(BuildBindingsCard(root));
            root.Add(BuildMessagesCard());
            root.Add(IAPInspectorUtil.CreateRuntimeCard(root, "Test the restore flow against the running store.", RuntimeKey, FillRuntime));
            root.Add(BuildEventsCard());
            return root;
        }

        private VisualElement BuildVisibilityCard(VisualElement root)
        {
            var card = IAPHelperUIStyle.CreateCard("🍎 Platform Visibility",
                "Apple requires a visible Restore Purchases control (App Review Guideline 3.1.1). Google Play and Amazon restore on their own at startup.");
            var modeProp = serializedObject.FindProperty(nameof(RestoreButton.visibilityMode));
            card.Add(new PropertyField(modeProp, "Visibility"));

            var table = new VisualElement { style = { marginTop = 6 } };
            card.Add(table);

            void Refresh()
            {
                serializedObject.Update();
                table.Clear();
                var mode = (RestoreButton.VisibilityMode)modeProp.enumValueIndex;
                var active = EditorUserBuildSettings.activeBuildTarget;

                foreach (var target in new[] { BuildTarget.iOS, BuildTarget.StandaloneOSX, BuildTarget.Android })
                {
                    bool visible = IsVisible(mode, target);
                    var label = IAPInspectorUtil.PlatformLabel(target) + (target == active ? "  ← active build target" : "");
                    table.Add(IAPInspectorUtil.KeyValue(label, visible ? "Visible" : "Hidden", visible ? "pass" : "info"));
                }

                table.Add(IAPInspectorUtil.KeyValue("Editor Play Mode", IsVisible(mode, BuildTarget.NoTarget) ? "Visible" : "Hidden", "info"));

                if (mode == RestoreButton.VisibilityMode.Hidden)
                    table.Add(IAPHelperUIStyle.CreateCallout("Hidden everywhere: an iOS build needs another restore entry point or it can be rejected.", "warn"));
                else if (mode == RestoreButton.VisibilityMode.AppleOnly)
                    table.Add(IAPHelperUIStyle.CreateCallout("The object is switched off on other platforms, so a layout group closes the gap by itself.", "info"));
            }

            Refresh();
            root.TrackPropertyValue(modeProp, _ => Refresh());
            return card;
        }

        // Mirrors IAPRestoreButton.ApplyPlatformVisibility (Editor Play Mode is neither iPhone nor macOS player).
        private static bool IsVisible(RestoreButton.VisibilityMode mode, BuildTarget target) => mode switch
        {
            RestoreButton.VisibilityMode.AlwaysShow => true,
            RestoreButton.VisibilityMode.Hidden => false,
            _ => target == BuildTarget.iOS || target == BuildTarget.StandaloneOSX
        };

        private VisualElement BuildBindingsCard(VisualElement root)
        {
            var card = IAPHelperUIStyle.CreateCard("🔗 UI Bindings", "Unassigned fields are auto-resolved from this object and its children on Awake.");

            var buttonRow = new IAPStatusRow("Restore Button", true, "Starts the restore when clicked. No OnClick entry is needed.");
            var loadingRow = new IAPStatusRow("Loading Indicator", false, "CanvasGroup shown while the restore runs.");
            card.Add(buttonRow);
            card.Add(loadingRow);

            var clickWarning = new VisualElement { style = { marginTop = 4 } };
            card.Add(clickWarning);

            void Refresh()
            {
                // Awake resolves the button from this object or a child, so a missing reference is only a problem without one.
                bool hasButton = Comp.buttonRestore != null || Comp.GetComponentInChildren<UnityEngine.UI.Button>(true) != null;
                buttonRow.Set(hasButton, Comp.buttonRestore != null ? "✓ Bound" : "✓ Auto (child)");
                loadingRow.Set(Comp.loadingIndicator != null);

                clickWarning.Clear();
                int clicks = IAPInspectorUtil.PersistentClickCount(Comp.buttonRestore);
                if (clicks > 0)
                    clickWarning.Add(IAPHelperUIStyle.CreateCallout(
                        $"The Restore Button also has {clicks} OnClick entr{(clicks == 1 ? "y" : "ies")}: they run next to the restore this " +
                        "component starts (a leftover RestorePurchase call restores twice).", "warn"));
            }

            Refresh();
            root.TrackSerializedObjectValue(serializedObject, _ => Refresh());

            card.Add(new PropertyField(serializedObject.FindProperty(nameof(RestoreButton.buttonRestore))));
            card.Add(new PropertyField(serializedObject.FindProperty(nameof(RestoreButton.loadingIndicator))));
            return card;
        }

        private static VisualElement BuildMessagesCard()
        {
            var card = IAPHelperUIStyle.CreateCard("🌐 Failure Messages",
                "Texts passed to On Restore Failed. A cancelled store sheet sends nothing.");

            foreach (var (term, when) in MessageTerms)
            {
                card.Add(new Label($"\"{term}\": when {when}") { style = { unityFontStyleAndWeight = UnityEngine.FontStyle.Bold, marginTop = 6 } });
                var preview = new IAPTermPreview();
                preview.Refresh(term);
                card.Add(preview);
            }

            if (IAPLocalization.IsAvailable && IAPLocalization.MissingKeys().Count > 0)
                card.Add(IAPInspectorUtil.ToolbarButton("✚ Create missing IAP Helper terms in I2", () => IAPLocalization.CreateMissingTerms()));

            return card;
        }

        private string RuntimeKey()
        {
            var helper = IAPHelper.Instance;
            return helper == null ? "none" : $"{helper.IsConnected}|{helper.IsStoreReady}|{Comp.gameObject.activeInHierarchy}";
        }

        private void FillRuntime(VisualElement body)
        {
            var helper = IAPHelper.Instance;
            if (helper == null)
            {
                body.Add(IAPHelperUIStyle.CreateCallout("No IAPHelper instance is running.", "warn"));
                return;
            }

            body.Add(IAPInspectorUtil.KeyValue("Store", helper.IsStoreReady ? "Ready" : helper.IsConnected ? "Loading products" : "Not connected",
                helper.IsStoreReady ? "pass" : "warn"));
            body.Add(IAPInspectorUtil.KeyValue("This object", Comp.gameObject.activeInHierarchy ? "Visible" : "Hidden by visibility mode", "info"));
            body.Add(IAPInspectorUtil.ToolbarButton("↺ Restore Now (test)", Comp.RestorePurchases));
        }

        private VisualElement BuildEventsCard()
        {
            var card = IAPHelperUIStyle.CreateCard("⚡ Events",
                "Restored products are granted through IAPHelper's product events. Use these for feedback: \"nothing to restore\", close the dialog.");
            card.Add(new PropertyField(serializedObject.FindProperty(nameof(RestoreButton.onRestoreSuccess)), "On Restore Success"));
            card.Add(new PropertyField(serializedObject.FindProperty(nameof(RestoreButton.onRestoreFailed)), "On Restore Failed (string = message)"));
            return card;
        }
    }
}
