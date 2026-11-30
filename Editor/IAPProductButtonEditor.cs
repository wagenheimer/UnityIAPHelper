using System.Collections.Generic;
using System.Linq;

using UnityEditor;
using UnityEditor.UIElements;

using UnityEngine;
using UnityEngine.UIElements;

// The namespaced type, not the global alias: the editor then covers both (editorForChildClasses).
using ProductButton = Wagenheimer.IAPHelper.UI.IAPProductButton;

namespace Wagenheimer.IAPHelper.Editor
{
    /// <summary>
    /// UI Toolkit Inspector for <see cref="IAPProductButton"/>: catalog product picker with store ids and type,
    /// live binding status, owned-state explanation with an I2 Localization preview of the owned text, and a
    /// Play Mode card with the live store state and a test purchase.
    /// </summary>
    [CustomEditor(typeof(ProductButton), true)]
    public class IAPProductButtonEditor : UnityEditor.Editor
    {
        private const string CustomIdOption = "[Custom ID...]";

        // The I2 term IAP Helper seeds for "already purchased"; offered when ownedText is plain text.
        private const string SuggestedOwnedTerm = "purchased";

        private ProductButton Comp => (ProductButton)target;

        public override VisualElement CreateInspectorGUI()
        {
            var root = new VisualElement();
            IAPHelperUIStyle.Apply(root);

            root.Add(BuildProductCard(root));
            root.Add(BuildBindingsCard(root));
            root.Add(BuildOwnedCard(root));
            root.Add(IAPInspectorUtil.CreateRuntimeCard(root, "Live store state for this product.", RuntimeKey, FillRuntime));
            root.Add(BuildEventsCard());
            return root;
        }

        #region Product

        private VisualElement BuildProductCard(VisualElement root)
        {
            var card = IAPHelperUIStyle.CreateCard("🎯 Product", "The catalog product this button sells. Price, title and owned state come from it.");
            var idProp = serializedObject.FindProperty(nameof(ProductButton.productId));

            var pickerHost = new VisualElement();
            card.Add(pickerHost);
            card.Add(new PropertyField(idProp, "Product ID"));

            var info = new VisualElement { style = { marginTop = 6 } };
            card.Add(info);

            void Refresh()
            {
                serializedObject.Update();
                BuildPicker(pickerHost, idProp);
                FillProductInfo(info, idProp.stringValue);
            }

            Refresh();
            root.TrackPropertyValue(idProp, _ => Refresh());
            return card;
        }

        private void BuildPicker(VisualElement host, SerializedProperty idProp)
        {
            host.Clear();
            var helper = IAPCatalogLookup.Find(out _);
            var ids = helper?.products?.Where(p => p != null && !string.IsNullOrEmpty(p.id)).Select(p => p.id).Distinct().ToList()
                      ?? new List<string>();
            if (ids.Count == 0) return;

            var options = new List<string>(ids) { CustomIdOption };
            int index = ids.IndexOf(idProp.stringValue);
            var dropdown = new PopupField<string>("Catalog Product", options, index >= 0 ? index : options.Count - 1);
            dropdown.RegisterValueChangedCallback(evt =>
            {
                if (evt.newValue == CustomIdOption) return;
                idProp.stringValue = evt.newValue;
                serializedObject.ApplyModifiedProperties();
            });
            host.Add(dropdown);
        }

        private static void FillProductInfo(VisualElement info, string productId)
        {
            info.Clear();
            var product = IAPCatalogLookup.FindProduct(productId, out var helper, out var location);

            if (helper == null)
            {
                info.Add(IAPHelperUIStyle.CreateCallout(
                    "No IAPHelper found in the open scenes or in a project prefab, so the product can't be checked. " +
                    "Add the IAPHelper component to your bootstrap/Main prefab.", "warn"));
                info.Add(IAPInspectorUtil.ToolbarButton("↻ Search again", () => { IAPCatalogLookup.Invalidate(); FillProductInfo(info, productId); }));
                return;
            }

            if (string.IsNullOrEmpty(productId) || product == null)
            {
                info.Add(IAPHelperUIStyle.CreateCallout(
                    string.IsNullOrEmpty(productId)
                        ? "No product selected: the button can't buy anything."
                        : $"\"{productId}\" is not in the catalog of {location}. The purchase will fail with ProductUnavailable.", "warn"));
                return;
            }

            var header = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, marginBottom = 4 } };
            header.Add(IAPHelperUIStyle.CreateBadge("✓ In catalog", "pass"));
            var typeBadge = IAPHelperUIStyle.CreateProductTypeBadge(product.type);
            typeBadge.style.marginLeft = 4;
            header.Add(typeBadge);
            info.Add(header);

            info.Add(IAPInspectorUtil.KeyValue("Apple App Store", StoreId(product.appleId, product.id)));
            info.Add(IAPInspectorUtil.KeyValue("Google Play", StoreId(product.googlePlayId, product.id)));
            info.Add(IAPInspectorUtil.KeyValue("Amazon", StoreId(product.amazonId, product.id)));
            if (!string.IsNullOrEmpty(product.priceFallback))
                info.Add(IAPInspectorUtil.KeyValue("Editor/offline price", product.priceFallback));
            info.Add(new Label($"Catalog: {location}") { style = { fontSize = 10, opacity = 0.6f, marginTop = 2, whiteSpace = WhiteSpace.Normal } });

            if (product.type == UnityEngine.Purchasing.ProductType.Consumable)
                info.Add(IAPHelperUIStyle.CreateCallout("Consumable: it is never \"owned\", so the Owned State settings below don't apply.", "info"));
        }

        private static string StoreId(string storeId, string id) => string.IsNullOrEmpty(storeId) ? $"{id}  (same as id)" : storeId;

        #endregion

        #region Bindings

        private VisualElement BuildBindingsCard(VisualElement root)
        {
            var card = IAPHelperUIStyle.CreateCard("🔗 UI Bindings",
                "Filled in at runtime from the catalog. Unassigned fields are auto-resolved from children on Awake.");

            card.Add(IAPInspectorUtil.ToolbarButton("✨ Auto-Resolve Now", () =>
            {
                Undo.RecordObject(Comp, "Auto-Resolve IAP Bindings");
                Comp.AutoResolveComponents();
                EditorUtility.SetDirty(Comp);
                serializedObject.Update();
            }));

            var rows = new (IAPStatusRow Row, System.Func<bool> IsSet)[]
            {
                (new IAPStatusRow("Buy Button", true, "Starts the purchase when clicked. No OnClick entry is needed."), () => Comp.buttonBuy != null),
                (new IAPStatusRow("Price Label", true, "Shows the store's localized price, or the owned text once bought."), () => Comp.labelPrice != null),
                (new IAPStatusRow("Title Label", false, "Store title of the product."), () => Comp.labelTitle != null),
                (new IAPStatusRow("Description Label", false, "Store description of the product."), () => Comp.labelDescription != null),
                (new IAPStatusRow("Owned Badge", false, "Active only while the product is owned."), () => Comp.ownedBadge != null),
                (new IAPStatusRow("Loading Indicator", false, "CanvasGroup shown while the purchase runs."), () => Comp.loadingIndicator != null),
            };

            var status = new VisualElement { style = { marginTop = 6, marginBottom = 6 } };
            foreach (var r in rows) status.Add(r.Row);
            card.Add(status);

            var clickWarning = new VisualElement();
            card.Add(clickWarning);

            void Refresh()
            {
                foreach (var r in rows) r.Row.Set(r.IsSet());

                clickWarning.Clear();
                int clicks = IAPInspectorUtil.PersistentClickCount(Comp.buttonBuy);
                if (clicks > 0)
                    clickWarning.Add(IAPHelperUIStyle.CreateCallout(
                        $"The Buy Button also has {clicks} OnClick entr{(clicks == 1 ? "y" : "ies")} in the Inspector. They run on every tap, " +
                        "next to the purchase this component starts: remove them unless that is intended.", "warn"));
            }

            Refresh();
            root.TrackSerializedObjectValue(serializedObject, _ => Refresh());

            foreach (var field in new[] { "buttonBuy", "labelPrice", "labelTitle", "labelDescription", "imageIcon", "ownedBadge", "loadingIndicator" })
                card.Add(new PropertyField(serializedObject.FindProperty(field)));

            return card;
        }

        #endregion

        #region Owned state

        private VisualElement BuildOwnedCard(VisualElement root)
        {
            var card = IAPHelperUIStyle.CreateCard("🛡️ Owned State", "What the button does once a non-consumable or subscription is owned.");
            var behaviorProp = serializedObject.FindProperty(nameof(ProductButton.ownedStateBehavior));
            var textProp = serializedObject.FindProperty(nameof(ProductButton.ownedText));

            card.Add(new PropertyField(behaviorProp, "When Owned"));
            var behaviorNote = new VisualElement();
            card.Add(behaviorNote);

            card.Add(new PropertyField(textProp, "Owned Text (text or I2 term)"));
            var preview = new IAPTermPreview(SuggestedOwnedTerm, term =>
            {
                textProp.stringValue = term;
                serializedObject.ApplyModifiedProperties();
            });
            card.Add(preview);

            void Refresh()
            {
                serializedObject.Update();
                var behavior = (ProductButton.OwnedBehavior)behaviorProp.enumValueIndex;
                behaviorNote.Clear();
                behaviorNote.Add(IAPHelperUIStyle.CreateCallout(Describe(behavior), "info"));

                bool textVisible = behavior != ProductButton.OwnedBehavior.HideGameObject;
                preview.style.display = textVisible ? DisplayStyle.Flex : DisplayStyle.None;
                preview.Refresh(textProp.stringValue);
            }

            Refresh();
            root.TrackPropertyValue(behaviorProp, _ => Refresh());
            root.TrackPropertyValue(textProp, _ => Refresh());
            return card;
        }

        private static string Describe(ProductButton.OwnedBehavior behavior) => behavior switch
        {
            ProductButton.OwnedBehavior.DisableButton => "The button stays visible but can't be clicked; the price label shows the owned text.",
            ProductButton.OwnedBehavior.HideButton => "Only the Buy Button is hidden; the rest of this object (and the price label) stays visible.",
            ProductButton.OwnedBehavior.HideGameObject => "This whole object is hidden once owned, so the owned text is never seen. Good for offers that make no sense after buying.",
            _ => "Nothing changes: the button can still be clicked (the store answers \"already owned\" and the grant runs again)."
        };

        #endregion

        #region Runtime & events

        private string RuntimeKey()
        {
            var helper = IAPHelper.Instance;
            return helper == null
                ? "none"
                : $"{helper.IsConnected}|{helper.IsStoreReady}|{helper.GetPrice(Comp.productId)}|{helper.HasPurchased(Comp.productId)}|{Comp.OwnedLabel}";
        }

        private void FillRuntime(VisualElement body)
        {
            var helper = IAPHelper.Instance;
            if (helper == null)
            {
                body.Add(IAPHelperUIStyle.CreateCallout("No IAPHelper instance is running.", "warn"));
                return;
            }

            var id = Comp.productId;
            body.Add(IAPInspectorUtil.KeyValue("Store", helper.IsStoreReady ? "Ready" : helper.IsConnected ? "Loading products" : "Not connected",
                helper.IsStoreReady ? "pass" : "warn"));
            body.Add(IAPInspectorUtil.KeyValue("Price", string.IsNullOrEmpty(helper.GetPrice(id)) ? "—" : helper.GetPrice(id)));
            body.Add(IAPInspectorUtil.KeyValue("Owned", helper.HasPurchased(id) ? "Yes" : "No", helper.HasPurchased(id) ? "pass" : "info"));
            body.Add(IAPInspectorUtil.KeyValue("Owned text shows", Comp.OwnedLabel));

            var actions = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            actions.Add(IAPInspectorUtil.ToolbarButton("🛒 Buy Now (test)", Comp.BuyNow));
            actions.Add(IAPInspectorUtil.ToolbarButton("↻ Refresh UI", Comp.RefreshUI));
            body.Add(actions);
        }

        private VisualElement BuildEventsCard()
        {
            var card = IAPHelperUIStyle.CreateCard("⚡ Events",
                "Grant the content in IAPHelper's product events (they also run on restore). Use these for UI only: close the dialog, play a sound.");
            card.Add(new PropertyField(serializedObject.FindProperty(nameof(ProductButton.onPurchaseSuccess)), "On Purchase Success (also when already owned)"));
            card.Add(new PropertyField(serializedObject.FindProperty(nameof(ProductButton.onPurchaseFailed)), "On Purchase Failed (string = reason)"));
            return card;
        }

        #endregion
    }
}
