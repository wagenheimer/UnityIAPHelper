using System;
using System.Collections.Generic;
using UnityEngine;
#if WAGENHEIMER_DEBUGKIT
using System.Text;
using UnityEngine.Purchasing;
using UnityEngine.UIElements;
using Wagenheimer.DebugKit;
#endif

namespace Wagenheimer.IAPHelper.UI
{
#if WAGENHEIMER_DEBUGKIT
    /// <summary>
    /// IAP page of the shared Wagenheimer debug overlay (<c>com.wagenheimer.debugkit</c>) for testing
    /// multi-product IAP flows: store inspection, entitlement state, simulated grant/revoke/restore and
    /// the IAP log. Available in Development Builds and the Unity Editor.
    /// </summary>
    [AddComponentMenu("Wagenheimer/IAP Helper/IAP Debug Overlay")]
    [DisallowMultipleComponent]
    public class IAPDebugOverlay : DebugModule
    {
        // The log itself lives in IAPLog (kept from app start); the overlay only renders the newest lines.
        private const int MaxLogLines = 150;

        private static readonly Color ProductColor = new Color(0.08f, 0.08f, 0.11f);
        private static readonly Color NotOwnedColor = new Color(0.25f, 0.26f, 0.32f);

        private Label _connectedBadge;
        private Label _productsBadge;
        private Label _autoRestoreBadge;
        private Label _fallbackValue;
        private VisualElement _productsContainer;
        private string _productsState;
        private VisualElement _logBox;
        private Label _logStatusLabel;
        private Button _shareButton;
        private volatile bool _logDirty;
        private bool _errorsOnly;

        public IAPDebugOverlay()
        {
            toggleKey = KeyCode.F10;
        }

        public override string Title => "IAP Helper";
        public override string Hint => "Store status, products, QA purchases and IAP log";
        public override int Order => 30;
        public override float RefreshInterval => 0.4f;

        public override string Badge
        {
            get
            {
                int errors = CountErrors();
                if (errors > 0) return $"{errors} ERR";

                return IsStoreConnected ? "CONNECTED" : "OFFLINE";
            }
        }

        public override Color BadgeColor =>
            CountErrors() > 0 ? DebugUi.Red : IsStoreConnected ? DebugUi.Green : DebugUi.Amber;

        private static bool IsStoreConnected => IAPHelper.Instance != null && IAPHelper.Instance.IsConnected;

        private static int CountErrors()
        {
            int errors = 0;
            foreach (var entry in IAPLog.Snapshot())
            {
                if (entry.Level == IAPLogLevel.Error) errors++;
            }
            return errors;
        }

        #region Unity Lifecycle

        protected override void OnEnable()
        {
            base.OnEnable();
            IAPLog.OnEntryAdded += OnLogEntry;

            if (IAPHelper.Instance != null)
            {
                IAPHelper.Instance.OnEntitlementGranted += OnGranted;
                IAPHelper.Instance.OnEntitlementRevoked += OnRevoked;
                IAPHelper.Instance.OnPurchasesFetched   += OnRestored;
                IAPHelper.Instance.OnConnectionFailed   += OnConnFailed;
            }
        }

        protected override void OnDisable()
        {
            base.OnDisable();
            IAPLog.OnEntryAdded -= OnLogEntry;

            if (IAPHelper.Instance != null)
            {
                IAPHelper.Instance.OnEntitlementGranted -= OnGranted;
                IAPHelper.Instance.OnEntitlementRevoked -= OnRevoked;
                IAPHelper.Instance.OnPurchasesFetched   -= OnRestored;
                IAPHelper.Instance.OnConnectionFailed   -= OnConnFailed;
            }
        }

        #endregion

        #region Event Handlers

        private void OnGranted(string id)     => Log($"GRANTED: {id}");
        private void OnRevoked(string id)     => Log($"REVOKED: {id}");
        private void OnRestored(Orders _)     => Log("FETCH PURCHASES completed");
        private void OnConnFailed(string msg) => Log($"CONN FAILED: {msg}");

        // IAPLog can be written from any thread: only flag the UI to refresh on the main thread.
        private void OnLogEntry(IAPLogEntry _) => _logDirty = true;

        private static void Log(string msg) => IAPLog.Info($"[IAPDebugOverlay] {msg}");

        #endregion

        #region Content

        protected override void BuildContent(VisualElement content)
        {
            BuildStatusSection(content);
            BuildGlobalActionsSection(content);

            _productsContainer = new VisualElement();
            _productsState = null;
            content.Add(_productsContainer);

            BuildEventLogSection(content);
        }

        protected override void RefreshContent()
        {
            RefreshStatus();
            RefreshProducts();

            _shareButton.style.display = IAPLog.ShareHandler != null ? DisplayStyle.Flex : DisplayStyle.None;

            if (_logDirty)
            {
                _logDirty = false;
                RefreshEventLog();
            }
        }

        private void BuildStatusSection(VisualElement content)
        {
            var card = DebugUi.Card(content, "Store & System Status");

            var badges = DebugUi.ButtonRow(card);
            _connectedBadge = DebugUi.Badge(badges, "DISCONNECTED", DebugUi.Amber);
            _productsBadge = DebugUi.Badge(badges, "PRODUCTS PENDING", DebugUi.Amber);
            _autoRestoreBadge = DebugUi.Badge(badges, "AUTO-RESTORE OFF", DebugUi.Muted);
            _connectedBadge.style.marginRight = 6;
            _productsBadge.style.marginRight = 6;

            DebugUi.Row(card, "Platform", Application.platform.ToString());
            _fallbackValue = DebugUi.Row(card, "Fallback Delegate");
        }

        private void RefreshStatus()
        {
            var helper = IAPHelper.Instance;
            bool connected = helper != null && helper.IsConnected;
            bool loaded = helper != null && helper.ProductsLoaded;
            bool autoRestore = helper != null && helper.autoRestorePurchases;

            DebugUi.SetBadge(_connectedBadge, connected ? "CONNECTED" : "DISCONNECTED", connected ? DebugUi.Green : DebugUi.Amber);
            DebugUi.SetBadge(_productsBadge, loaded ? "PRODUCTS LOADED" : "PRODUCTS PENDING", loaded ? DebugUi.Green : DebugUi.Amber);
            DebugUi.SetBadge(_autoRestoreBadge, autoRestore ? "AUTO-RESTORE ON" : "AUTO-RESTORE OFF", autoRestore ? DebugUi.Cyan : DebugUi.Muted);
            _fallbackValue.text = IAPHelper.HasPurchasedFallback != null ? "Wired (Active)" : "Store + PlayerPrefs Only";
        }

        private void BuildGlobalActionsSection(VisualElement content)
        {
            var card = DebugUi.Card(content, "Global QA Actions");
            var row = DebugUi.ButtonRow(card);

            DebugUi.Button(row, "Force Init", () =>
            {
                var helper = IAPHelper.Instance;
                if (helper == null) return;

                helper.Initialize();
                Log("Initialize() called.");
            }, DebugButtonStyle.Primary);

            DebugUi.Button(row, "Restore All", () =>
            {
                var helper = IAPHelper.Instance;
                if (helper == null) return;

                helper.FetchPurchases();
                Log("FetchPurchases() called.");
            });

            DebugUi.Button(row, "Clear Keys", () =>
            {
                var helper = IAPHelper.Instance;
                if (helper == null) return;

                ClearAllFallbacks(helper);
                Log("All PlayerPrefs fallback keys cleared.");
                RefreshContent();
            }, DebugButtonStyle.Danger);

            DebugUi.Button(DebugUi.ButtonRow(card), "Copy Diagnostics Report", () =>
            {
                GUIUtility.systemCopyBuffer = GenerateReport();
                Log("Diagnostic report copied to clipboard.");
            });
        }

        #endregion

        #region Products

        // Rebuilt only when something it shows changed, so buttons stay put between refreshes.
        private void RefreshProducts()
        {
            var helper = IAPHelper.Instance;
            string state = DescribeProducts(helper);
            if (state == _productsState) return;

            _productsState = state;
            _productsContainer.Clear();
            var card = DebugUi.Card(_productsContainer, "Configured Products Catalog");

            if (helper == null || helper.products == null || helper.products.Count == 0)
            {
                DebugUi.Label(card, helper == null ? "IAPHelper instance is null." : "No products configured.", 11, DebugUi.Muted);
                return;
            }

            foreach (var product in helper.products)
            {
                BuildProductRow(card, helper, product);
            }
        }

        private static string DescribeProducts(IAPHelper helper)
        {
            if (helper == null) return "null";

            var sb = new StringBuilder().Append(helper.GetHashCode());
            if (helper.products == null) return sb.ToString();

            foreach (var p in helper.products)
            {
                sb.Append('|').Append(p.id).Append(';').Append(p.type)
                  .Append(';').Append(helper.GetPrice(p.id))
                  .Append(';').Append(helper.HasPurchased(p.id))
                  .Append(';').Append(IsPrefOwned(p))
                  .Append(';').Append(IsFallbackOwned(p));
            }
            return sb.ToString();
        }

        private static bool IsFallbackOwned(ProductConfig product) =>
            IAPHelper.HasPurchasedFallback != null && IAPHelper.HasPurchasedFallback(product.id);

        private static bool IsPrefOwned(ProductConfig product) =>
            !string.IsNullOrEmpty(product.playerPrefsFallbackKey) &&
            PlayerPrefs.GetInt(product.playerPrefsFallbackKey, 0) == 1;

        private void BuildProductRow(VisualElement parent, IAPHelper helper, ProductConfig product)
        {
            var box = DebugUi.Card(parent);
            box.style.backgroundColor = ProductColor;
            box.style.marginBottom = 6;

            bool fallbackOwned = IsFallbackOwned(product);
            bool prefOwned = IsPrefOwned(product);
            bool isOwned = helper.HasPurchased(product.id);
            string price = helper.GetPrice(product.id);

            var header = DebugUi.ButtonRow(box);
            var id = DebugUi.Label(header, product.id, 11.5f, DebugUi.Cyan);
            id.style.unityFontStyleAndWeight = FontStyle.Bold;
            id.style.marginRight = 6;
            DebugUi.Badge(header, product.type.ToString(), DebugUi.ButtonColor).style.marginRight = 6;
            DebugUi.Label(header, !string.IsNullOrEmpty(price) ? price : "-", 11, DebugUi.Muted).style.marginRight = 6;
            DebugUi.Badge(header, isOwned ? "OWNED" : "NOT OWNED", isOwned ? DebugUi.Green : NotOwnedColor);

            var sources = DebugUi.Label(box,
                $"Store: {(isOwned && !prefOwned && !fallbackOwned ? "YES" : "-")}  |  Prefs: {(prefOwned ? "YES" : "-")}  |  Fallback: {(fallbackOwned ? "YES" : "-")}",
                10, DebugUi.Muted);
            sources.style.marginBottom = 4;

            var actions = DebugUi.ButtonRow(box);

            DebugUi.Button(actions, "Simulate Grant", () =>
            {
                if (!string.IsNullOrEmpty(product.playerPrefsFallbackKey))
                {
                    PlayerPrefs.SetInt(product.playerPrefsFallbackKey, 1);
                    PlayerPrefs.Save();
                }
                product.onEntitlementGranted?.Invoke();
                Log($"Simulated grant: {product.id}");
                RefreshContent();
            });

            if (product.type == ProductType.NonConsumable)
            {
                DebugUi.Button(actions, "Revoke", () =>
                {
                    helper.DebugRevokeEntitlement(product.id);
                    Log($"Revoked: {product.id}");
                    RefreshContent();
                }, DebugButtonStyle.Danger);

                DebugUi.Button(actions, "Revoke & Restore", () =>
                {
                    helper.DebugResetAndRestore(product.id);
                    Log($"Revoke & Restore triggered: {product.id}");
                    RefreshContent();
                }, DebugButtonStyle.Danger);
            }

            DebugUi.Button(actions, "Buy", () =>
            {
                helper.Purchase(product.id);
                Log($"Purchase initiated: {product.id}");
            }, DebugButtonStyle.Primary);
        }

        private static void ClearAllFallbacks(IAPHelper helper)
        {
            if (helper.products == null) return;

            foreach (var p in helper.products)
            {
                if (!string.IsNullOrEmpty(p.playerPrefsFallbackKey))
                    PlayerPrefs.DeleteKey(p.playerPrefsFallbackKey);
            }
            PlayerPrefs.Save();
        }

        private static string GenerateReport()
        {
            var helper = IAPHelper.Instance;
            var sb = new StringBuilder();
            sb.AppendLine("=== Unity IAP Helper Diagnostic Report ===");
            sb.AppendLine($"Timestamp: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"Initialized: {helper != null}");
            sb.AppendLine($"Is Connected: {helper?.IsConnected}");
            sb.AppendLine($"Products Loaded: {helper?.ProductsLoaded}");
            sb.AppendLine($"Auto-Restore: {helper?.autoRestorePurchases}");
            sb.AppendLine($"Platform: {Application.platform}");
            if (helper?.products != null)
            {
                sb.AppendLine("Products:");
                foreach (var p in helper.products)
                {
                    bool owned = helper.HasPurchased(p.id);
                    sb.AppendLine($"  - ID: {p.id} | Type: {p.type} | Owned: {owned} | FallbackKey: {p.playerPrefsFallbackKey}");
                }
            }
            sb.AppendLine("===========================================");
            sb.AppendLine();
            sb.Append(IAPLog.ToText());
            return sb.ToString();
        }

        #endregion

        #region Log

        private void BuildEventLogSection(VisualElement content)
        {
            var card = DebugUi.Card(content, "IAP Log");
            DebugUi.Label(card, "Everything IAP-related since app start (newest first)", 11, DebugUi.Muted).style.marginBottom = 6;

            var row = DebugUi.ButtonRow(card);
            DebugUi.Button(row, "Copy", CopyLog, DebugButtonStyle.Mini);
            DebugUi.Button(row, "Save", SaveLog, DebugButtonStyle.Mini);
            _shareButton = DebugUi.Button(row, "Share", ShareLog, DebugButtonStyle.Mini);

            Button errorsButton = null;
            errorsButton = DebugUi.Button(row, _errorsOnly ? "Errors only: on" : "Errors only: off", () =>
            {
                _errorsOnly = !_errorsOnly;
                errorsButton.text = _errorsOnly ? "Errors only: on" : "Errors only: off";
                RefreshEventLog();
            }, DebugButtonStyle.Mini);

            DebugUi.Button(row, "Clear", () =>
            {
                IAPLog.Clear();
                RefreshEventLog();
            }, DebugButtonStyle.Mini);

            _logStatusLabel = DebugUi.Label(card, string.Empty, 10, DebugUi.Cyan);
            _logStatusLabel.style.marginBottom = 4;

            _logBox = DebugUi.LogBox(card);
            _logBox.style.minHeight = 50;
            RefreshEventLog();
        }

        private void RefreshEventLog()
        {
            _logBox.Clear();

            List<IAPLogEntry> entries = IAPLog.Snapshot();
            int shown = 0;

            for (int i = entries.Count - 1; i >= 0 && shown < MaxLogLines; i--)
            {
                var entry = entries[i];
                if (_errorsOnly && entry.Level != IAPLogLevel.Error)
                    continue;

                DebugUi.LogLine(_logBox, $"{entry.Time:HH:mm:ss.fff} {entry.Message}", ColorForLevel(entry.Level));
                shown++;
            }

            if (shown == 0)
                DebugUi.Label(_logBox, _errorsOnly ? "No errors." : "No events yet.", 10.5f, DebugUi.Muted);
        }

        private static Color ColorForLevel(IAPLogLevel level) => level switch
        {
            IAPLogLevel.Error => DebugUi.Red,
            IAPLogLevel.Warning => DebugUi.Amber,
            _ => DebugUi.Text
        };

        private void CopyLog()
        {
            GUIUtility.systemCopyBuffer = IAPLog.ToText();
            _logStatusLabel.text = $"Copied {IAPLog.Count} log entries to the clipboard.";
        }

        private void SaveLog()
        {
            var path = IAPLog.SaveToFile();
            _logStatusLabel.text = path != null ? $"Saved to: {path}" : "Could not save the log file (see the console).";
        }

        private void ShareLog()
        {
            try
            {
                IAPLog.ShareHandler?.Invoke(IAPLog.ToText());
                _logStatusLabel.text = "Log sent to the share handler.";
            }
            catch (Exception ex)
            {
                _logStatusLabel.text = $"Share failed: {ex.Message}";
            }
        }

        #endregion

        #region Factory Method

        /// <summary>
        /// Creates an IAPDebugOverlay GameObject dynamically at runtime if one does not already exist.
        /// </summary>
        public static IAPDebugOverlay CreateOverlay()
        {
#if UNITY_2022_2_OR_NEWER
            var existing = FindAnyObjectByType<IAPDebugOverlay>();
#else
            var existing = FindObjectOfType<IAPDebugOverlay>();
#endif
            if (existing != null) return existing;

            var go = new GameObject("IAPDebugOverlay", typeof(IAPDebugOverlay));
            return go.GetComponent<IAPDebugOverlay>();
        }

        #endregion
    }
#else
    /// <summary>
    /// Inert placeholder used while <c>com.wagenheimer.debugkit</c> is not installed. Install it to get
    /// the in-game IAP debug page.
    /// </summary>
    [AddComponentMenu("Wagenheimer/IAP Helper/IAP Debug Overlay")]
    [DisallowMultipleComponent]
    public class IAPDebugOverlay : MonoBehaviour
    {
        // Same serialized names as the real overlay, so scene values survive installing the kit.
        public KeyCode toggleKey = KeyCode.F10;
        public bool enableInReleaseBuilds;

        public void SetOpen(bool open) { }

        public static IAPDebugOverlay CreateOverlay()
        {
#if UNITY_2022_2_OR_NEWER
            var existing = FindAnyObjectByType<IAPDebugOverlay>();
#else
            var existing = FindObjectOfType<IAPDebugOverlay>();
#endif
            if (existing != null) return existing;

            var go = new GameObject("IAPDebugOverlay", typeof(IAPDebugOverlay));
            return go.GetComponent<IAPDebugOverlay>();
        }
    }
#endif
}

/// <summary>
/// Global namespace alias for convenience in inspector and prefab references.
/// </summary>
public class IAPDebugOverlay : Wagenheimer.IAPHelper.UI.IAPDebugOverlay
{
}
