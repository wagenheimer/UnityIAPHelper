using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using UnityEngine;
using Unity.Services.Core;
using UnityEngine.Purchasing;

namespace Wagenheimer.IAPHelper
{
    /// <summary>
    /// Production-ready In-App Purchases helper for Unity IAP v5 (com.unity.purchasing 5.4.3+).
    /// Implements the mandatory two-step purchase flow (Pending -> Confirm), robust event handling,
    /// and cross-platform store product resolution.
    /// </summary>
    public class IAPHelper : MonoBehaviour
    {
        #region Singleton

        public static IAPHelper Instance { get; private set; }

        /// <summary>
        /// Optional hook for external game save systems to report owned products (e.g. SaveData.UnlockedGame).
        /// </summary>
        public static Func<string, bool> HasPurchasedFallback;

        // Which store-id branch this build compiles (see the product definition mapping in Initialize).
#if AMAZON_STORE || UNITY_AMAZON
        private const string StoreIdBranch = "Amazon id";
#elif UNITY_ANDROID
        private const string StoreIdBranch = "Google Play id";
#elif UNITY_IOS || UNITY_STANDALONE_OSX
        private const string StoreIdBranch = "Apple id";
#else
        private const string StoreIdBranch = "main id";
#endif

        #endregion

        #region Store Controller

        private StoreController _storeController;
        private bool _initializing;

        /// <summary>True while the store-controller handlers are attached; re-initializing must not attach them twice.</summary>
        private bool _eventsRegistered;

        /// <summary>True while a products fetch is in flight — Unity IAP rejects a second one with "FetchProducts cannot be invoked if a fetch is already in progress".</summary>
        private bool _fetchingProducts;

        /// <summary>A fetch was requested while another was in flight; run it as soon as that one finishes.</summary>
        private bool _pendingProductFetch;

        /// <summary>Consecutive failed product-fetch attempts, used for the retry backoff.</summary>
        private int _productFetchAttempt;

        private Coroutine _productFetchRetryRoutine;

        /// <summary>Consecutive failed store-connection attempts, used for the reconnect backoff.</summary>
        private int _storeConnectAttempt;

        private Coroutine _storeConnectRetryRoutine;

        /// <summary>
        /// How long a connect or product fetch may stay unanswered. The store sometimes never calls back; without
        /// this limit the helper stays "initializing" until the game is closed and no purchase can start.
        /// </summary>
        private const float StoreRequestTimeoutSeconds = 15f;

        private Coroutine _storeRequestWatchdog;

        /// <summary>
        /// Product IDs already granted in this session (prevents <see cref="OnEntitlementGranted"/> from
        /// firing repeatedly for the same purchase while reprocessing pending/confirmed orders).
        /// </summary>
        private readonly HashSet<string> _grantedProductIds = new HashSet<string>();

        /// <summary>
        /// Consumable orders already granted, keyed by transaction id. A consumable can be bought many times,
        /// so it is de-duplicated per order, never per product id. Persisted (see
        /// <see cref="ConsumableGrantsPrefsKey"/>) so an order re-delivered after a crash between the grant and
        /// <see cref="ConfirmPurchase"/> is not granted a second time on the next launch.
        /// </summary>
        private HashSet<string> _grantedConsumableOrders;

        private readonly List<string> _grantedConsumableOrderList = new List<string>();

        private const string ConsumableGrantsPrefsKey = "IAPHelper.GrantedConsumableOrders";
        private const int MaxRememberedConsumableOrders = 100;

        /// <summary>
        /// Orders already sent to <see cref="IStoreController.ConfirmPurchase"/> in this session. Unity IAP v5
        /// rejects the same <see cref="PendingOrder"/> a second time ("Duplicate order requested for
        /// confirmation"), which surfaced to the player as a failed purchase even though it had succeeded.
        /// </summary>
        private readonly HashSet<string> _confirmationRequests = new HashSet<string>();

        private float _lastResumeFetchTime = float.NegativeInfinity;
        private const float ResumeFetchCooldownSeconds = 5f;

        /// <summary>Set on an auth-account change so the next successful fetch reconciles (revokes) entitlements the new account no longer owns.</summary>
        private bool _reconcileOnNextFetch;

        #endregion

        #region Configuration

        [Header("Products Configuration")]
        public List<ProductConfig> products = new List<ProductConfig>
        {
            new ProductConfig
            {
                id = "unlockfullgame",
                type = ProductType.NonConsumable,
                amazonId = ""
            }
        };

        public bool initializeOnStart = true;

        [Tooltip("Automatically detects and sets autoRestorePurchases according to the runtime platform (True on Android/Amazon, False on iOS/macOS).")]
        public bool autoConfigurePlatformRestore = true;

        /// <summary>
        /// When enabled, automatically calls <see cref="FetchPurchases"/> right after connecting to the store.
        /// <para><b>Android (Google Play / Amazon):</b> Strongly recommended <c>true</c> (or use <see cref="RecommendedAutoRestoreForCurrentPlatform"/>).
        /// The query is 100% silent and requires no password prompt, ensuring non-consumable purchases (e.g. Unlock Game)
        /// are restored automatically when the player reinstalls the game or switches devices, replacing the old IAPListener flow.</para>
        /// <para><b>iOS / macOS (Apple):</b> Recommended <c>false</c>. Apple's App Store Review Guidelines
        /// require purchase restoration to be triggered by an explicit user action (e.g. a 'Restore Purchases' button)
        /// to avoid unexpected Apple ID authentication prompts on launch.</para>
        /// </summary>
        [Tooltip("Automatically restores purchases on connect. Recommended TRUE on Android/Amazon and FALSE on iOS/macOS (Apple).")]
        public bool autoRestorePurchases = false;

        /// <summary>
        /// Returns the recommended autoRestorePurchases setting for the current platform:
        /// <c>true</c> for Android/Amazon (silent and required for restoring on reinstall),
        /// <c>false</c> for iOS/macOS (requires a manual button per Apple's policy).
        /// </summary>
        public static bool RecommendedAutoRestoreForCurrentPlatform =>
            Application.platform == RuntimePlatform.Android;

        /// <summary>
        /// Automatically sets <see cref="autoRestorePurchases"/> based on the current runtime platform.
        /// </summary>
        public void ConfigureAutoRestoreByPlatform()
        {
            autoRestorePurchases = RecommendedAutoRestoreForCurrentPlatform;
        }

        public bool processPendingOnFetch = true;
        public bool logPurchasesFetchFailures = false;

        [Tooltip("When enabled, every successful purchase fetch revokes any entitlement the store no longer reports as owned (e.g. Google Play refunds). Off by default because a transient/empty fetch during a flaky connection could revoke a real purchase.")]
        public bool reconcileEntitlementsOnFetch = false;

        [Tooltip("Automatically attaches the in-game IAPDebugOverlay in Editor and Development Builds. No manual scene setup or code required.")]
        public bool enableDebugOverlay = true;

        [Header("Resilience")]
        [Tooltip("How many times a failed product fetch (e.g. a flaky store connection) is retried before the failure is reported to the game.")]
        [Range(0, 5)] public int productFetchMaxRetries = 3;

        [Tooltip("Delay before the first product-fetch retry; it doubles on every further attempt.")]
        public float productFetchRetryDelaySeconds = 3f;

        [Tooltip("How many times a failed store connection (e.g. Google Play Billing unavailable) is retried before the failure is reported to the game.")]
        [Range(0, 5)] public int storeConnectMaxRetries = 2;

        [Tooltip("Delay before the first reconnect attempt; it doubles on every further attempt.")]
        public float storeConnectRetryDelaySeconds = 5f;

        #endregion

        [Tooltip("Every IAPHelper event as an Inspector UnityEvent, in one place: connection, products, purchase, restore and entitlement. Wire game methods here with zero code.")]
        public IAPGlobalEvents globalEvents = new IAPGlobalEvents();

        /// <summary>
        /// Invokes a serialized UnityEvent without letting a broken listener abort the store flow.
        /// </summary>
        private static void Raise(string eventName, Action invoke)
        {
            try
            {
                invoke();
            }
            catch (Exception ex)
            {
                Debug.LogError($"[IAPHelper] Error in globalEvents.{eventName} listener: {ex.Message}");
            }
        }

        #region Events

        public event Action OnInitialized;
        public event Action<string> OnConnectionFailed;
        public event Action<List<Product>> OnProductsFetched;
        public event Action<string> OnProductsFetchFailed;
        public event Action<Orders> OnPurchasesFetched;
        public event Action<string> OnPurchasesFetchFailed;
        public event Action<PendingOrder> OnPurchasePending;
        public event Action<Order> OnPurchaseConfirmed;
        public event Action<FailedOrder> OnPurchaseFailed;
        public event Action<DeferredOrder> OnPurchaseDeferred;
        public event Action<Entitlement> OnCheckEntitlement;

        /// <summary>
        /// Fired exactly once per product, as soon as the helper determines the player owns it — whether
        /// through a live purchase (<see cref="PendingOrder"/>), a restore detected on boot
        /// (<see cref="FetchPurchases"/>), or a re-fetch triggered when the app regains focus.
        /// <para>
        /// Unlike the local callback passed to <see cref="PurchaseAsync"/>, this subscription is permanent:
        /// the game should use it (typically once, at boot) to unlock the purchased content
        /// (e.g. <c>SaveData.UnlockedGame = true</c>). This guarantees the purchase is granted even if the
        /// purchase UI has already been closed, its timeout has elapsed, or the app was minimized during the
        /// store's payment flow.
        /// </para>
        /// </summary>
        public event Action<string> OnEntitlementGranted;

        /// <summary>
        /// Fired when an Apple App Store promotional purchase is initiated by the player from the App Store page.
        /// </summary>
        public event Action<Product> OnPromotionalPurchaseIntercepted;

        /// <summary>
        /// Fired when a purchase is rejected before reaching the store (store not connected or the
        /// product catalog has not loaded yet). Arguments: product id and reason. Use it to show
        /// immediate UI feedback instead of leaving the button waiting.
        /// </summary>
        public event Action<string, string> OnPurchaseUnavailable;

        /// <summary>
        /// Raised with the product id when the player dismisses the payment sheet (nothing failed, nothing charged).
        /// <see cref="OnPurchaseFailed"/> still fires too, for older callers; new UI should use this one to just
        /// close its "please wait" state without an error message.
        /// </summary>
        public event Action<string> OnPurchaseCancelled;

        /// <summary>Last product id passed to <see cref="Purchase"/>; used to identify a cancelled order that carries no cart.</summary>
        private static string s_lastRequestedProductId;

        /// <summary>
        /// Fired when an entitlement is revoked by the store (e.g. Apple refund or family sharing cancellation).
        /// </summary>
        public event Action<string> OnEntitlementRevoked;

        #endregion

        #region Properties

        public bool IsInitialized { get; private set; }
        public bool IsConnected { get; private set; }
        public bool ProductsLoaded { get; private set; }

        /// <summary>True when the store is connected and the product catalog is available.</summary>
        public bool IsStoreReady => IsConnected && ProductsLoaded;

        #endregion

        #region Unity Lifecycle

        protected virtual void Awake()
        {
            if (Instance != null && Instance != this)
            {
                DiscardDuplicate();
                return;
            }

            Instance = this;
            DontDestroyOnLoad(gameObject);

            if (autoConfigurePlatformRestore)
            {
                ConfigureAutoRestoreByPlatform();
            }

            if (enableDebugOverlay && (Application.isEditor || Debug.isDebugBuild))
            {
                EnsureDebugOverlay();
            }
        }

        /// <summary>
        /// A second helper only ever removes itself. Destroying its whole GameObject silently took down whatever else
        /// lived there (a game's Main/bootstrap object that also did <c>AddComponent&lt;IAPHelper&gt;()</c>), so the
        /// GameObject goes only when nothing but IAP components is on it.
        /// </summary>
        private void DiscardDuplicate()
        {
            bool hostsOtherComponents = HostsNonIAPComponents(gameObject);
            Debug.LogWarning(
                $"[IAPHelper] Duplicate IAPHelper on '{gameObject.name}' ignored; the active one is on '{Instance.gameObject.name}'. " +
                (hostsOtherComponents
                    ? "Only this component is removed because the GameObject carries other components. Remove the extra IAPHelper (or the AddComponent call that creates it)."
                    : "Its GameObject only held IAP components, so it is destroyed."),
                this);

            if (hostsOtherComponents) Destroy(this);
            else Destroy(gameObject);
        }

        /// <summary>True when <paramref name="go"/> carries anything besides its Transform and IAP Helper components.</summary>
        internal static bool HostsNonIAPComponents(GameObject go)
        {
            foreach (var component in go.GetComponents<Component>())
            {
                if (component == null) continue; // missing script
                if (component is Transform) continue;
                string ns = component.GetType().Namespace ?? string.Empty;
                if (ns.StartsWith(typeof(IAPHelper).Namespace ?? "\0", System.StringComparison.Ordinal)) continue;
                return true;
            }
            return false;
        }

        private void EnsureDebugOverlay()
        {
#if WAGENHEIMER_DEBUGKIT
            if (Wagenheimer.DebugKit.DebugKit.IsStripped)
                return;
#endif

#if UNITY_2022_2_OR_NEWER
            if (GetComponent<UI.IAPDebugOverlay>() == null && FindAnyObjectByType<UI.IAPDebugOverlay>() == null)
#else
            if (GetComponent<UI.IAPDebugOverlay>() == null && FindObjectOfType<UI.IAPDebugOverlay>() == null)
#endif
            {
                gameObject.AddComponent<UI.IAPDebugOverlay>();
            }
        }

        protected virtual void Start()
        {
            if (initializeOnStart)
            {
                Initialize();
            }
        }

        public async Task<bool> EnsureInitializedAsync(float timeoutSeconds = 10f)
        {
            if (IsInitialized)
                return true;

            var tcs = new TaskCompletionSource<bool>();
            Action onInit = null;
            Action<string> onFail = null;
            Action<string> onProductsFail = null;

            void Unsubscribe()
            {
                OnInitialized -= onInit;
                OnConnectionFailed -= onFail;
                OnProductsFetchFailed -= onProductsFail;
            }

            onInit = () =>
            {
                Unsubscribe();
                tcs.TrySetResult(true);
            };

            onFail = _ =>
            {
                Unsubscribe();
                tcs.TrySetResult(false);
            };

            // A failed product fetch means the store will never be ready for purchases; resolve
            // immediately instead of waiting for the full timeout.
            onProductsFail = _ =>
            {
                Unsubscribe();
                tcs.TrySetResult(false);
            };

            OnInitialized += onInit;
            OnConnectionFailed += onFail;
            OnProductsFetchFailed += onProductsFail;

            // A user-facing attempt (opening the purchase form) gets a fresh reconnect budget.
            _storeConnectAttempt = 0;

            Initialize();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using (cts.Token.Register(() => tcs.TrySetResult(false)))
            {
                var result = await tcs.Task.ConfigureAwait(false);
                Unsubscribe();
                return result;
            }
        }

        protected virtual void OnDestroy()
        {
            CancelStoreRequestWatchdog();
            CancelProductFetchRetry();
            CancelStoreReconnect();
            UnregisterEvents();
        }

        /// <summary>
        /// Re-fetches pending purchases when the app returns to the foreground. Covers the case where the
        /// user finishes payment in the store's native UI (Google Play / App Store), which runs on top of the
        /// app and can leave it paused/unfocused long enough for <see cref="PurchaseAsync"/>'s timeout to
        /// expire before the confirmation arrives.
        /// </summary>
        protected virtual void OnApplicationPause(bool pauseStatus)
        {
            if (!pauseStatus)
                TryRefetchPurchasesOnResume();
        }

        protected virtual void OnApplicationFocus(bool hasFocus)
        {
            if (hasFocus)
                TryRefetchPurchasesOnResume();
        }

        private void TryRefetchPurchasesOnResume()
        {
            if (!IsConnected || !autoRestorePurchases)
                return;

            // OnApplicationPause and OnApplicationFocus tend to fire almost together on resume;
            // avoid two redundant fetches back-to-back.
            if (Time.unscaledTime - _lastResumeFetchTime < ResumeFetchCooldownSeconds)
                return;

            _lastResumeFetchTime = Time.unscaledTime;
            Debug.Log("[IAPHelper] App regained focus - re-fetching purchases (self-heal for pending orders).");
            FetchPurchases();
        }

        #endregion

        #region Initialization

        public async void Initialize()
        {
            // A second helper destroys itself in Awake, but this call can still reach it (an async Initialize on a
            // dead object connects the shared store controller and then drops its handlers, leaving the real
            // Instance with a store that is "connected" in the log but never ready). Always drive the live one.
            if (Instance != null && Instance != this)
            {
                Debug.LogWarning($"[IAPHelper#{GetHashCode()}] Initialize() called on a duplicate helper; forwarding to the active instance #{Instance.GetHashCode()}.");
                Instance.Initialize();
                return;
            }

            // A store that dropped after the catalog loaded must be able to connect again.
            if (IsInitialized && IsConnected)
            {
                Debug.LogWarning("[IAPHelper] Already initialized.");
                return;
            }

            if (_initializing)
            {
                Debug.Log("[IAPHelper] Initialization already in progress.");
                return;
            }

            _initializing = true;

            try
            {
                await EnsureUnityServicesAsync();

                Debug.Log($"[IAPHelper#{GetHashCode()}] Initializing StoreController v5 (isInstance={Instance == this})...");

                // Reuse the controller: the service is a singleton, and re-initializing (e.g. after a failed
                // product fetch) must not attach a second set of handlers to it - that made every store
                // event fire twice, and two back-to-back FetchProducts is exactly what Unity IAP rejects.
                _storeController ??= UnityIAPServices.StoreController();

                RegisterEvents();

                _storeController.ProcessPendingOrdersOnPurchasesFetched(processPendingOnFetch);

                if (IsConnected)
                {
                    // The store is still connected from a previous attempt; only the catalog is missing.
                    // Connecting again would fire OnStoreConnected (and another fetch) for nothing.
                    Debug.Log("[IAPHelper] Store already connected; re-fetching the catalog only.");
                    _initializing = false;
                    FetchProducts();
                    return;
                }

                Debug.Log("[IAPHelper] Connecting to the store...");
                StartStoreRequestWatchdog();
                await _storeController.Connect();
            }
            catch (Exception ex)
            {
                _initializing = false;
                CancelStoreRequestWatchdog();

                if (ScheduleStoreReconnect())
                {
                    Debug.LogWarning($"[IAPHelper] Exception during initialization ({ex.Message}). Reconnect {_storeConnectAttempt}/{storeConnectMaxRetries} scheduled.");
                    return;
                }

                Debug.LogError($"[IAPHelper] Exception during initialization: {ex.Message}\n{ex.StackTrace}");
                OnConnectionFailed?.Invoke(ex.Message);
                Raise(nameof(IAPGlobalEvents.onConnectionFailed), () => globalEvents.onConnectionFailed?.Invoke(ex.Message));
            }
        }

        /// <summary>Upper bound for the Unity Services init, so a slow/offline start never holds the store connection.</summary>
        private const int UnityServicesInitTimeoutMs = 10000;

        /// <summary>
        /// IAP v5 resolves store-specific product ids through Unity Gaming Services. Without this, every restored
        /// purchase logged "Store override reverse-lookup failed ... Unity Services not initialised". Purchases
        /// still work without it, so a failure or timeout is only a warning and the store connection goes on.
        /// Calling InitializeAsync when the game already initialized the services is a no-op.
        /// </summary>
        private static async Task EnsureUnityServicesAsync()
        {
            if (UnityServices.State == ServicesInitializationState.Initialized) return;

            try
            {
                var init = UnityServices.InitializeAsync();
                if (await Task.WhenAny(init, Task.Delay(UnityServicesInitTimeoutMs)) != init)
                {
                    Debug.LogWarning("[IAPHelper] Unity Services did not initialize within 10 s; connecting to the store anyway (store-override id lookup unavailable).");
                    return;
                }
                await init; // surfaces a failure as an exception
                Debug.Log("[IAPHelper] Unity Services initialized.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[IAPHelper] Unity Services init failed ({ex.Message}); connecting to the store anyway (store-override id lookup unavailable).");
            }
        }

        private void RegisterEvents()
        {
            if (_storeController == null) return;

            // Idempotent: Initialize() can run again after a failed connect/fetch. Attaching the handlers a
            // second time made each store event fire twice (two FetchProducts per OnStoreConnected).
            if (_eventsRegistered) return;
            _eventsRegistered = true;

            _storeController.OnStoreConnected += HandleStoreConnected;
            _storeController.OnStoreDisconnected += HandleStoreDisconnected;

            _storeController.OnProductsFetched += HandleProductsFetched;
            _storeController.OnProductsFetchFailed += HandleProductsFetchFailed;

            _storeController.OnPurchasesFetched += HandlePurchasesFetched;
            _storeController.OnPurchasesFetchFailed += HandlePurchasesFetchFailed;

            _storeController.OnPurchasePending += HandlePurchasePending;
            _storeController.OnPurchaseConfirmed += HandlePurchaseConfirmed;
            _storeController.OnPurchaseFailed += HandlePurchaseFailed;
            _storeController.OnPurchaseDeferred += HandlePurchaseDeferred;

            _storeController.OnCheckEntitlement += HandleCheckEntitlement;

            _storeController.OnAuthAccountChanged += HandleAuthAccountChanged;

            if (_storeController.AppleStoreExtendedPurchaseService != null)
            {
                _storeController.AppleStoreExtendedPurchaseService.OnPromotionalPurchaseIntercepted += HandlePromotionalPurchaseIntercepted;
                _storeController.AppleStoreExtendedPurchaseService.OnEntitlementRevoked += HandleAppleEntitlementRevoked;
            }
        }

        private void UnregisterEvents()
        {
            if (_storeController == null || !_eventsRegistered) return;
            _eventsRegistered = false;

            _storeController.OnStoreConnected -= HandleStoreConnected;
            _storeController.OnStoreDisconnected -= HandleStoreDisconnected;

            _storeController.OnProductsFetched -= HandleProductsFetched;
            _storeController.OnProductsFetchFailed -= HandleProductsFetchFailed;

            _storeController.OnPurchasesFetched -= HandlePurchasesFetched;
            _storeController.OnPurchasesFetchFailed -= HandlePurchasesFetchFailed;

            _storeController.OnPurchasePending -= HandlePurchasePending;
            _storeController.OnPurchaseConfirmed -= HandlePurchaseConfirmed;
            _storeController.OnPurchaseFailed -= HandlePurchaseFailed;
            _storeController.OnPurchaseDeferred -= HandlePurchaseDeferred;

            _storeController.OnCheckEntitlement -= HandleCheckEntitlement;

            _storeController.OnAuthAccountChanged -= HandleAuthAccountChanged;

            if (_storeController.AppleStoreExtendedPurchaseService != null)
            {
                _storeController.AppleStoreExtendedPurchaseService.OnPromotionalPurchaseIntercepted -= HandlePromotionalPurchaseIntercepted;
                _storeController.AppleStoreExtendedPurchaseService.OnEntitlementRevoked -= HandleAppleEntitlementRevoked;
            }
        }

        #endregion

        #region Store Event Handlers

        private void HandleStoreConnected()
        {
            IsConnected = true;
            CancelStoreRequestWatchdog();
            CancelStoreReconnect();
            Debug.Log($"[IAPHelper#{GetHashCode()}] Connected to the store successfully.");

            FetchProducts();

            if (autoRestorePurchases)
            {
                FetchPurchases();
            }
        }

        private void HandleStoreDisconnected(StoreConnectionFailureDescription failure)
        {
            IsConnected = false;
            _initializing = false;
            _fetchingProducts = false;
            _pendingProductFetch = false;
            CancelStoreRequestWatchdog();
            CancelProductFetchRetry();

            // A dropped/unavailable store connection (e.g. "GooglePlayStore connection failed" on a device
            // whose Play Store was updating or offline) is usually transient: reconnect before telling the
            // game - and crash reporting - that the store is unavailable.
            if (ScheduleStoreReconnect())
            {
                Debug.LogWarning($"[IAPHelper] Disconnected from the store: {failure.message}. Reconnect {_storeConnectAttempt}/{storeConnectMaxRetries} scheduled.");
                return;
            }

            // Depois de esgotar as reconexões, a loja continua indisponível: o jogo precisa saber
            // (evento), mas isso NÃO é um erro de código — é dispositivo sem Play Store/offline/
            // loja atualizando. Logar como erro mandava o Sentry abrir um "erro" para cada um
            // desses casos (STORM-TALE-2-D). O evento continua disparando para a UI.
            Debug.LogWarning($"[IAPHelper] Disconnected from the store: {failure.message}");
            OnConnectionFailed?.Invoke(failure.message);
            Raise(nameof(IAPGlobalEvents.onConnectionFailed), () => globalEvents.onConnectionFailed?.Invoke(failure.message));
        }

        /// <summary>Starts a backoff reconnect; false when out of retries or the helper is shutting down.</summary>
        private bool ScheduleStoreReconnect()
        {
            if (!isActiveAndEnabled || storeConnectMaxRetries <= 0 || _storeConnectAttempt >= storeConnectMaxRetries)
                return false;

            float delay = storeConnectRetryDelaySeconds * Mathf.Pow(2f, _storeConnectAttempt);
            _storeConnectAttempt++;
            CancelStoreReconnect();
            _storeConnectRetryRoutine = StartCoroutine(ReconnectStoreAfter(delay));
            return true;
        }

        private IEnumerator ReconnectStoreAfter(float delay)
        {
            yield return new WaitForSecondsRealtime(delay);
            _storeConnectRetryRoutine = null;

            if (IsConnected)
                yield break;

            Debug.Log($"[IAPHelper] Reconnecting to the store (attempt {_storeConnectAttempt}/{storeConnectMaxRetries})...");
            Initialize();
        }

        private void CancelStoreReconnect()
        {
            if (_storeConnectRetryRoutine == null) return;

            StopCoroutine(_storeConnectRetryRoutine);
            _storeConnectRetryRoutine = null;
        }

        private void HandleAuthAccountChanged()
        {
            Debug.Log("[IAPHelper] Auth account changed. Re-fetching catalog and reconciling entitlements...");
            _reconcileOnNextFetch = true;
            FetchProducts();
            FetchPurchases();
        }

        #endregion

        #region Products Management

        public void FetchProducts()
        {
            if (!IsConnected)
            {
                Debug.LogWarning("[IAPHelper] Cannot fetch products: store not connected.");
                return;
            }

            // Unity IAP refuses a second FetchProducts while one is running. That happens naturally when
            // the auth account changes (Google Play Games sign-in) right after the store connects, or when
            // a form retries. Coalesce the request instead of letting the store throw.
            if (_fetchingProducts)
            {
                _pendingProductFetch = true;
                Debug.Log("[IAPHelper] Product fetch already in progress; the new request will run when it finishes.");
                return;
            }

            _fetchingProducts = true;
            _pendingProductFetch = false;

            try
            {
                Debug.Log("[IAPHelper] Fetching products...");

                var productDefinitions = new List<ProductDefinition>();
                foreach (var product in products)
                {
                    string storeSpecificId = product.id;

#if AMAZON_STORE || UNITY_AMAZON
                    if (!string.IsNullOrEmpty(product.amazonId))
                        storeSpecificId = product.amazonId;
#elif UNITY_ANDROID
                    if (!string.IsNullOrEmpty(product.googlePlayId))
                        storeSpecificId = product.googlePlayId;
#elif UNITY_IOS || UNITY_STANDALONE_OSX
                    if (!string.IsNullOrEmpty(product.appleId))
                        storeSpecificId = product.appleId;
#endif

                    Debug.Log($"[IAPHelper] Product '{product.id}' ({product.type}) -> store id '{storeSpecificId}' [{StoreIdBranch}]");

                    if (!string.IsNullOrEmpty(storeSpecificId) && storeSpecificId != product.id)
                    {
                        productDefinitions.Add(new ProductDefinition(product.id, storeSpecificId, product.type));
                    }
                    else
                    {
                        productDefinitions.Add(new ProductDefinition(product.id, product.type));
                    }
                }

                StartStoreRequestWatchdog();
                _storeController.FetchProducts(productDefinitions);
            }
            catch (Exception ex)
            {
                CancelStoreRequestWatchdog();
                _initializing = false;
                _fetchingProducts = false;
                Debug.LogError($"[IAPHelper] Error fetching products: {ex.Message}");
            }
        }

        private void HandleProductsFetched(List<Product> fetchedProducts)
        {
            ProductsLoaded = true;
            IsInitialized = true;
            _initializing = false;
            _fetchingProducts = false;
            _productFetchAttempt = 0;
            CancelStoreRequestWatchdog();
            CancelProductFetchRetry();
            // A loaded catalog proves the store connection is healthy, so the reconnect budget starts over.
            _storeConnectAttempt = 0;
            CancelStoreReconnect();

            Debug.Log($"[IAPHelper] Products loaded successfully: {fetchedProducts?.Count ?? 0}");

            if (fetchedProducts != null)
            {
                foreach (var p in fetchedProducts)
                {
                    Debug.Log($"  - {p.definition.id} ({p.definition.type}): {p.metadata?.localizedPriceString} (Available: {p.availableToPurchase})");
                }
            }

            OnProductsFetched?.Invoke(fetchedProducts);
            OnInitialized?.Invoke();
            Raise(nameof(IAPGlobalEvents.onProductsFetched), () => globalEvents.onProductsFetched?.Invoke());
            Raise(nameof(IAPGlobalEvents.onInitialized), () => globalEvents.onInitialized?.Invoke());

            // A caller asked for the catalog while this fetch was in flight (auth change, form retry).
            if (_pendingProductFetch)
            {
                _pendingProductFetch = false;
                FetchProducts();
            }
        }

        private void HandleProductsFetchFailed(ProductFetchFailed failure) =>
            FailProductFetch(failure?.FailureReason.ToString() ?? "Unknown");

        private void FailProductFetch(string reason)
        {
            _initializing = false;
            _fetchingProducts = false;
            _pendingProductFetch = false;
            CancelStoreRequestWatchdog();

            // A transient store failure is worth one more try before the game is told the catalog is
            // unavailable (and shows "purchase system not ready" to the player).
            if (ScheduleProductFetchRetry())
            {
                Debug.LogWarning($"[IAPHelper] Failed to load products ({reason}); retry {_productFetchAttempt}/{productFetchMaxRetries} scheduled.");
                return;
            }

            // Catálogo indisponível depois de todas as tentativas: o jogo recebe o evento e mostra
            // "loja indisponível". Não é defeito do jogo (rede/StoreKit/Play Store), então fica como
            // warning para não virar erro no Sentry (STORM-TALE-2-A).
            Debug.LogWarning($"[IAPHelper] Failed to load products: {reason}");
            OnProductsFetchFailed?.Invoke(reason);
            Raise(nameof(IAPGlobalEvents.onProductsFetchFailed), () => globalEvents.onProductsFetchFailed?.Invoke(reason));
        }

        /// <summary>Starts a backoff retry for the product catalog; false when out of retries or disconnected.</summary>
        private bool ScheduleProductFetchRetry()
        {
            if (!IsConnected || productFetchMaxRetries <= 0 || _productFetchAttempt >= productFetchMaxRetries)
                return false;

            float delay = productFetchRetryDelaySeconds * Mathf.Pow(2f, _productFetchAttempt);
            _productFetchAttempt++;
            CancelProductFetchRetry();
            _productFetchRetryRoutine = StartCoroutine(RetryProductFetchAfter(delay));
            return true;
        }

        private IEnumerator RetryProductFetchAfter(float delay)
        {
            yield return new WaitForSecondsRealtime(delay);
            _productFetchRetryRoutine = null;

            if (!IsConnected || IsInitialized)
                yield break;

            Debug.Log($"[IAPHelper] Retrying product fetch (attempt {_productFetchAttempt}/{productFetchMaxRetries})...");
            FetchProducts();
        }

        private void CancelProductFetchRetry()
        {
            if (_productFetchRetryRoutine == null) return;

            StopCoroutine(_productFetchRetryRoutine);
            _productFetchRetryRoutine = null;
        }

        private void StartStoreRequestWatchdog()
        {
            CancelStoreRequestWatchdog();
            if (isActiveAndEnabled)
                _storeRequestWatchdog = StartCoroutine(WatchStoreRequest());
        }

        private void CancelStoreRequestWatchdog()
        {
            if (_storeRequestWatchdog == null) return;

            StopCoroutine(_storeRequestWatchdog);
            _storeRequestWatchdog = null;
        }

        /// <summary>Treats an unanswered connect or product fetch as a failure, so it is retried or reported.</summary>
        private IEnumerator WatchStoreRequest()
        {
            yield return new WaitForSecondsRealtime(StoreRequestTimeoutSeconds);
            _storeRequestWatchdog = null;

            if (_fetchingProducts)
            {
                if (IsInitialized)
                {
                    // The catalog is already loaded; only release the slot so a later refresh can run.
                    _initializing = false;
                    _fetchingProducts = false;
                    _pendingProductFetch = false;
                    yield break;
                }

                FailProductFetch("Timeout");
                yield break;
            }

            if (!_initializing || IsConnected) yield break;

            _initializing = false;
            const string message = "Timed out connecting to the store";

            if (ScheduleStoreReconnect())
            {
                Debug.LogWarning($"[IAPHelper] {message}. Reconnect {_storeConnectAttempt}/{storeConnectMaxRetries} scheduled.");
                yield break;
            }

            Debug.LogWarning($"[IAPHelper] {message}.");
            OnConnectionFailed?.Invoke(message);
            Raise(nameof(IAPGlobalEvents.onConnectionFailed), () => globalEvents.onConnectionFailed?.Invoke(message));
        }

        #endregion

        #region Purchases Management

        public void FetchPurchases()
        {
            if (!IsConnected)
            {
                Debug.LogWarning("[IAPHelper] Cannot fetch purchases: store not connected.");
                return;
            }

            try
            {
                Debug.Log("[IAPHelper] Fetching existing purchases...");
                _storeController.FetchPurchases();
            }
            catch (Exception ex)
            {
                Debug.LogError($"[IAPHelper] Error fetching purchases: {ex.Message}");
            }
        }

        private void HandlePurchasesFetched(Orders orders)
        {
            int pendingCount = orders?.PendingOrders?.Count ?? 0;
            int confirmedCount = orders?.ConfirmedOrders?.Count ?? 0;

            Debug.Log($"[IAPHelper] Purchases fetched: {pendingCount} pending, {confirmedCount} confirmed.");

            if (orders != null)
            {
                // Confirmed: make sure the content was granted (idempotent, covers reinstall/device swap).
                if (orders.ConfirmedOrders != null)
                {
                    foreach (var order in orders.ConfirmedOrders)
                        GrantEntitlementIfNeeded(GetOrderProductId(order), null);
                }

                // Leftover pending orders from a previous session (e.g. the app was closed/killed by the OS
                // before ConfirmPurchase ran, or the original purchase's temporary listener had already
                // timed out). Without this, the order stays stuck as "Pending" in the store forever and the
                // player never receives the content even though they already paid - grant and confirm now.
                if (orders.PendingOrders != null)
                {
                    foreach (var order in orders.PendingOrders)
                    {
                        var productId = GetOrderProductId(order);
                        GrantEntitlementIfNeeded(productId, order);
                        ConfirmPurchase(order);
                    }
                }
            }

            // Account changed (or reconcileEntitlementsOnFetch is on): revoke anything the store no
            // longer reports as owned so a switched account / refund doesn't keep the content unlocked.
            if (_reconcileOnNextFetch || reconcileEntitlementsOnFetch)
            {
                _reconcileOnNextFetch = false;
                ReconcileEntitlements(orders);
            }

            OnPurchasesFetched?.Invoke(orders);
            Raise(nameof(IAPGlobalEvents.onPurchasesFetched), () => globalEvents.onPurchasesFetched?.Invoke());
        }

        /// <summary>
        /// Revokes every product granted this session that the authoritative fetch no longer reports as
        /// owned. Used on an auth-account change (always) and, opt-in via
        /// <see cref="reconcileEntitlementsOnFetch"/>, on every fetch to catch refunds (e.g. Google Play,
        /// which has no store-side revocation event).
        /// </summary>
        private void ReconcileEntitlements(Orders orders)
        {
            if (orders == null) return;

            var owned = new HashSet<string>();
            if (orders.ConfirmedOrders != null)
            {
                foreach (var order in orders.ConfirmedOrders)
                    owned.Add(GetOrderProductId(order));
            }

            // Snapshot the ids first: RevokeEntitlement mutates _grantedProductIds while we iterate.
            foreach (var productId in _grantedProductIds.ToList())
            {
                if (string.IsNullOrEmpty(productId) || owned.Contains(productId)) continue;
                Debug.Log($"[IAPHelper] '{productId}' is no longer owned by the store account - revoking entitlement.");
                RevokeEntitlement(productId);
            }
        }

        private void HandlePurchasesFetchFailed(PurchasesFetchFailureDescription failure)
        {
            if (logPurchasesFetchFailures)
            {
                Debug.LogWarning($"[IAPHelper] Failed to fetch purchases: {failure.message} ({failure.failureReason})");
            }
            OnPurchasesFetchFailed?.Invoke(failure.message);
            Raise(nameof(IAPGlobalEvents.onPurchasesFetchFailed), () => globalEvents.onPurchasesFetchFailed?.Invoke(failure.message));
        }

        #endregion

        #region Two-Step Purchase Flow

        public void Purchase(string productId)
        {
            s_lastRequestedProductId = productId;

            if (!IsStoreReady)
            {
                RejectPurchase(productId, "The store is not ready yet.");
                return;
            }

            try
            {
                var product = GetProduct(productId);
                if (product != null)
                {
                    Debug.Log($"[IAPHelper] Purchase('{productId}') -> store product '{product.definition.storeSpecificId}' ({product.metadata?.localizedPriceString}), available={product.availableToPurchase}, platform={Application.platform}. Opening the store...");
                    _storeController.PurchaseProduct(product);
                }
                else
                {
                    Debug.LogWarning($"[IAPHelper] Purchase('{productId}'): product not in the fetched cache, purchasing by id. Opening the store...");
                    _storeController.PurchaseProduct(productId);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[IAPHelper] Error purchasing product '{productId}': {ex.Message}");
                OnPurchaseUnavailable?.Invoke(productId, ex.Message);
            }
        }

        /// <summary>
        /// Purchases as soon as the store is ready. A tap right after startup, or while the catalog is still loading
        /// (or stuck), would otherwise fail at once: this waits up to <paramref name="timeoutSeconds"/>, nudging the
        /// connection / product fetch every few seconds, then falls back to <see cref="OnPurchaseUnavailable"/>.
        /// Calling it again while already waiting is ignored.
        /// </summary>
        public void PurchaseWhenReady(string productId, float timeoutSeconds = 10f)
        {
            s_lastRequestedProductId = productId;

            if (IsStoreReady)
            {
                Purchase(productId);
                return;
            }

            if (_waitingForStore)
            {
                Debug.Log($"[IAPHelper] Already waiting for the store; ignoring extra request for '{productId}'.");
                return;
            }

            _waitingForStore = true;
            StartCoroutine(WaitForStoreThenPurchase(productId, timeoutSeconds));
        }

        private bool _waitingForStore;

        private System.Collections.IEnumerator WaitForStoreThenPurchase(string productId, float timeoutSeconds)
        {
            const float kickEverySeconds = 3f;
            float start = Time.unscaledTime;
            float nextKick = start + kickEverySeconds;
            Debug.Log($"[IAPHelper] Store not ready for '{productId}' (init={IsInitialized} connected={IsConnected} products={ProductsLoaded}); waiting up to {timeoutSeconds:0}s.");

            while (!IsStoreReady && Time.unscaledTime - start < timeoutSeconds)
            {
                if (Time.unscaledTime >= nextKick)
                {
                    nextKick += kickEverySeconds;
                    Debug.Log($"[IAPHelper] Store still not ready, retrying (init={IsInitialized} connected={IsConnected} products={ProductsLoaded}).");
                    if (!IsConnected) Initialize();
                    else if (!ProductsLoaded) FetchProducts();
                }

                yield return null;
            }

            _waitingForStore = false;

            if (IsStoreReady)
            {
                Debug.Log($"[IAPHelper] Store became ready after {Time.unscaledTime - start:0.0}s; purchasing '{productId}'.");
                Purchase(productId);
                yield break;
            }

            RejectPurchase(productId, $"The store did not become ready within {timeoutSeconds:0}s (connected={IsConnected}, products={ProductsLoaded}).");
        }

        private void RejectPurchase(string productId, string reason)
        {
            // Every rejection is "the store is not ready" (offline, Play/App Store unavailable): the player's
            // environment, not a bug. A warning keeps it in the logs without raising a crash-reporter error.
            Debug.LogWarning($"[IAPHelper] Purchase('{productId}') rejected: {reason}");
            OnPurchaseUnavailable?.Invoke(productId, reason);
            Raise(nameof(IAPGlobalEvents.onPurchaseFailed), () => globalEvents.onPurchaseFailed?.Invoke(reason));
        }

        /// <summary>
        /// Starts a purchase and awaits its resolution (to drive UI feedback: loading, success, error).
        /// </summary>
        /// <remarks>
        /// Granting content and confirming the order with the store no longer depend on this Task or its
        /// timeout: that's done permanently and centrally in <see cref="HandlePurchasePending"/> and in
        /// <see cref="HandlePurchasesFetched"/>, subscribed since <see cref="RegisterEvents"/>. This means
        /// that even if this call times out (<paramref name="timeoutSeconds"/> — e.g. the user took a while
        /// to complete payment in the store's UI) or the purchase form has already been closed/destroyed, the
        /// purchase will still be granted and confirmed correctly as soon as the store's event arrives -
        /// including in a future session, via <see cref="FetchPurchases"/> on boot or on app resume.
        /// <paramref name="onGrantContent"/> here only exists to sync immediate UI feedback
        /// (e.g. closing the purchase dialog) while the form is still on screen.
        /// </remarks>
        public async Task<PurchaseResult> PurchaseAsync(string productId, Action onGrantContent = null, float timeoutSeconds = 60f)
        {
            // A second tap on the same product while its purchase is still open used to start a second store
            // request: Google Play rejects it with "Duplicate purchase attempted in quick succession"
            // (BillingResponseCode.DeveloperError, Sentry SANTAS-HOLIDAY-17). Join the running purchase instead.
            if (!string.IsNullOrEmpty(productId) && _purchasesInFlight.TryGetValue(productId, out var running))
            {
                Debug.LogWarning($"[IAPHelper] Purchase of '{productId}' is already in progress: joining it instead of asking the store again.");
                return await running;
            }

            var purchase = PurchaseCoreAsync(productId, onGrantContent, timeoutSeconds);
            if (string.IsNullOrEmpty(productId)) return await purchase;

            _purchasesInFlight[productId] = purchase;
            try
            {
                return await purchase;
            }
            finally
            {
                _purchasesInFlight.Remove(productId);
            }
        }

        /// <summary>Purchases currently waiting on the store, by product id (see <see cref="PurchaseAsync"/>).</summary>
        private readonly Dictionary<string, Task<PurchaseResult>> _purchasesInFlight = new Dictionary<string, Task<PurchaseResult>>();

        private async Task<PurchaseResult> PurchaseCoreAsync(string productId, Action onGrantContent, float timeoutSeconds)
        {
            var tcs = new TaskCompletionSource<PurchaseResult>();

            Debug.Log($"[IAPHelper] PurchaseAsync('{productId}') requested | connected={IsConnected}, productsLoaded={ProductsLoaded} | {DescribeOwnership(productId)}");

            if (TryGetOwnershipSource(productId, out var ownedSource))
            {
                Debug.Log($"[IAPHelper] '{productId}' is already owned via {ownedSource}: skipping the store purchase.");
                onGrantContent?.Invoke();
                return new PurchaseResult { IsSuccess = true, IsAlreadyOwned = true, ProductId = productId, OwnershipSource = ownedSource };
            }

            if (!IsStoreReady)
            {
                RejectPurchase(productId, "The store is not ready yet.");
                return new PurchaseResult
                {
                    IsSuccess = false,
                    ProductId = productId,
                    ErrorMessage = "The store is not ready yet."
                };
            }

            Action<string> onGranted = null;
            Action<Order> onConfirmed = null;
            Action<FailedOrder> onFailed = null;

            onGranted = grantedProductId =>
            {
                if (grantedProductId == productId)
                {
                    try
                    {
                        onGrantContent?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[IAPHelper] Error notifying UI about content grant: {ex.Message}");
                    }
                }
            };

            onConfirmed = order =>
            {
                var id = GetOrderProductId(order);
                if (id == productId)
                {
                    Cleanup();
                    if (order is ConfirmedOrder confirmed)
                    {
                        tcs.TrySetResult(new PurchaseResult { IsSuccess = true, ProductId = productId, ConfirmedOrder = confirmed });
                    }
                    else if (order is FailedOrder failedOrder)
                    {
                        // A DuplicateTransaction means the store already confirmed this order; the player
                        // owns it, so resolve the purchase as an already-owned success.
                        if (IsAlreadyOwnedFailure(failedOrder))
                        {
                            tcs.TrySetResult(new PurchaseResult
                            {
                                IsSuccess = true,
                                IsAlreadyOwned = true,
                                ProductId = productId,
                                FailureReason = failedOrder.FailureReason,
                                ErrorMessage = failedOrder.Details
                            });
                        }
                        else
                        {
                            tcs.TrySetResult(new PurchaseResult
                            {
                                IsSuccess = false,
                                ProductId = productId,
                                FailureReason = failedOrder.FailureReason,
                                ErrorMessage = failedOrder.Details
                            });
                        }
                    }
                }
            };

            onFailed = failedOrder =>
            {
                Cleanup();
                tcs.TrySetResult(new PurchaseResult
                {
                    IsSuccess = false,
                    ProductId = productId,
                    // A cancelled request is reported by iOS as Unknown + "Request Cancelled"; normalize it so
                    // the form can close silently instead of showing a "Purchase Failed!" error.
                    FailureReason = IsCancellation(failedOrder) ? PurchaseFailureReason.UserCancelled : failedOrder.FailureReason,
                    ErrorMessage = failedOrder.Details
                });
            };

            void Cleanup()
            {
                OnEntitlementGranted -= onGranted;
                OnPurchaseConfirmed -= onConfirmed;
                OnPurchaseFailed -= onFailed;
            }

            OnEntitlementGranted += onGranted;
            OnPurchaseConfirmed += onConfirmed;
            OnPurchaseFailed += onFailed;

            Purchase(productId);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using (cts.Token.Register(() =>
            {
                Cleanup();
                tcs.TrySetResult(new PurchaseResult
                {
                    IsSuccess = false,
                    ProductId = productId,
                    ErrorMessage = "Purchase timed out"
                });
            }))
            {
                return await tcs.Task.ConfigureAwait(false);
            }
        }

        private void HandlePurchasePending(PendingOrder order)
        {
            var productId = GetOrderProductId(order);
            Debug.Log($"[IAPHelper] Pending purchase for product: {productId}");

            // Grant content and confirm the order HERE, permanently - this does not depend on any UI
            // listening. Fixes the scenario where the purchase confirms after PurchaseAsync's timeout, or
            // after the purchase form has already been closed/destroyed (e.g. app minimized during the
            // store's native checkout).
            GrantEntitlementIfNeeded(productId, order);
            ConfirmPurchase(order);

            OnPurchasePending?.Invoke(order);
            Raise(nameof(IAPGlobalEvents.onPurchasePending), () => globalEvents.onPurchasePending?.Invoke(GetOrderProductId(order)));
        }

        /// <summary>
        /// Fires <see cref="OnEntitlementGranted"/> for <paramref name="productId"/>. Called from every code
        /// path that can indicate ownership of the product: a live purchase, a restore on boot, and a re-fetch
        /// on app resume. Non-consumables and subscriptions are granted once per session. A consumable is
        /// granted once per <paramref name="pendingOrder"/>, and only from a pending order: a confirmed or
        /// "already confirmed" consumable was already granted before it was confirmed.
        /// </summary>
        private void GrantEntitlementIfNeeded(string productId, PendingOrder pendingOrder)
        {
            if (string.IsNullOrEmpty(productId) || productId == "unknown")
                return;

            if (IsConsumable(productId))
            {
                GrantConsumableIfNeeded(productId, pendingOrder);
                return;
            }

            if (!_grantedProductIds.Add(productId))
                return;

            DispatchGrant(productId);
        }

        private void GrantConsumableIfNeeded(string productId, PendingOrder pendingOrder)
        {
            if (pendingOrder == null)
            {
                Debug.Log($"[IAPHelper] Consumable '{productId}' was already confirmed: it was granted when it was bought, so nothing is granted now.");
                return;
            }

            var transactionId = pendingOrder.Info?.TransactionID;
            var orderKey = GetConfirmationKey(pendingOrder);
            var orders = LoadGrantedConsumableOrders();

            if (orders.Contains(orderKey))
            {
                Debug.Log($"[IAPHelper] Consumable order for '{productId}' (transaction {transactionId}) was already granted; skipping duplicate.");
                return;
            }

            DispatchGrant(productId);

            // Remembered after the grant: if the app dies in between, the order is granted again on the next
            // launch rather than lost, so the player never pays for nothing.
            orders.Add(orderKey);
            if (!string.IsNullOrEmpty(transactionId))
                RememberConsumableOrder(orderKey);
        }

        private HashSet<string> LoadGrantedConsumableOrders()
        {
            if (_grantedConsumableOrders != null)
                return _grantedConsumableOrders;

            _grantedConsumableOrders = new HashSet<string>();
            var saved = PlayerPrefs.GetString(ConsumableGrantsPrefsKey, string.Empty);
            foreach (var key in saved.Split('\n'))
            {
                if (string.IsNullOrEmpty(key) || !_grantedConsumableOrders.Add(key)) continue;
                _grantedConsumableOrderList.Add(key);
            }

            return _grantedConsumableOrders;
        }

        private void RememberConsumableOrder(string orderKey)
        {
            _grantedConsumableOrderList.Add(orderKey);
            if (_grantedConsumableOrderList.Count > MaxRememberedConsumableOrders)
                _grantedConsumableOrderList.RemoveRange(0, _grantedConsumableOrderList.Count - MaxRememberedConsumableOrders);

            try
            {
                PlayerPrefs.SetString(ConsumableGrantsPrefsKey, string.Join("\n", _grantedConsumableOrderList));
                PlayerPrefs.Save();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[IAPHelper] Could not save the granted consumable orders: {ex.Message}");
            }
        }

        /// <summary>True when the product is a consumable, from the fetched catalog or else the product config.</summary>
        public bool IsConsumable(string productId)
        {
            var product = GetProduct(productId);
            if (product?.definition != null)
                return product.definition.type == ProductType.Consumable;

            return GetProductConfig(productId)?.type == ProductType.Consumable;
        }

        private void DispatchGrant(string productId)
        {
            Debug.Log($"[IAPHelper] Granting entitlement for: {productId}");

            // 1. Process ProductConfig triggers (PlayerPrefs fallback and per-product UnityEvent)
            var config = GetProductConfig(productId);
            if (config != null)
            {
                if (!string.IsNullOrEmpty(config.playerPrefsFallbackKey))
                {
                    try
                    {
                        PlayerPrefs.SetInt(config.playerPrefsFallbackKey, 1);
                        PlayerPrefs.Save();
                        Debug.Log($"[IAPHelper] PlayerPrefs fallback key saved: {config.playerPrefsFallbackKey} = 1");
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[IAPHelper] Failed saving PlayerPrefs fallback for '{productId}': {ex.Message}");
                    }
                }

                try
                {
                    config.onEntitlementGranted?.Invoke();
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[IAPHelper] Error invoking onEntitlementGranted UnityEvent for '{productId}': {ex.Message}");
                }
            }

            // 2. Fire global C# event
            try
            {
                OnEntitlementGranted?.Invoke(productId);
                Raise(nameof(IAPGlobalEvents.onEntitlementGranted), () => globalEvents.onEntitlementGranted?.Invoke(productId));
            }
            catch (Exception ex)
            {
                Debug.LogError($"[IAPHelper] Error granting entitlement for '{productId}': {ex.Message}");
            }
        }

        public void ConfirmPurchase(PendingOrder order)
        {
            if (order == null)
            {
                Debug.LogError("[IAPHelper] Cannot confirm: PendingOrder is null!");
                return;
            }

            var productId = GetOrderProductId(order);
            var confirmationKey = GetConfirmationKey(order);

            if (!_confirmationRequests.Add(confirmationKey))
            {
                Debug.Log($"[IAPHelper] Confirmation already requested for '{productId}' (transaction {order.Info?.TransactionID}); skipping duplicate.");
                return;
            }

            try
            {
                Debug.Log($"[IAPHelper] Confirming order with the store for: {productId}");
                _storeController.ConfirmPurchase(order);
            }
            catch (Exception ex)
            {
                // Let a later fetch retry this order instead of leaving it unconfirmable for the session.
                _confirmationRequests.Remove(confirmationKey);
                Debug.LogError($"[IAPHelper] Error confirming purchase: {ex.Message}");
            }
        }

        /// <summary>
        /// Stable key for an order so the same pending order is confirmed only once. Falls back to the
        /// product plus object hash when the store did not provide a transaction id.
        /// </summary>
        private static string GetConfirmationKey(Order order)
        {
            var transactionId = order?.Info?.TransactionID;
            return string.IsNullOrEmpty(transactionId)
                ? GetOrderProductId(order) + "|" + (order?.GetHashCode() ?? 0)
                : transactionId;
        }

        private void HandlePurchaseConfirmed(Order order)
        {
            var productId = GetOrderProductId(order);

            if (order is ConfirmedOrder)
            {
                Debug.Log($"[IAPHelper] Purchase confirmed successfully: {productId}");
                Raise(nameof(IAPGlobalEvents.onPurchaseSuccess), () => globalEvents.onPurchaseSuccess?.Invoke(productId));
            }
            else if (order is FailedOrder failed)
            {
                if (IsAlreadyOwnedFailure(failed))
                {
                    // The store already completed and confirmed this order (e.g. a re-confirm during
                    // restore/relaunch). That is ownership, not a failure - grant and report success.
                    Debug.Log($"[IAPHelper] Purchase already confirmed for '{productId}' (DuplicateTransaction) - treating as success.");
                    GrantEntitlementIfNeeded(productId, null);
                    Raise(nameof(IAPGlobalEvents.onPurchaseSuccess), () => globalEvents.onPurchaseSuccess?.Invoke(productId));
                }
                else
                {
                    // Allow a later fetch to retry an order the store really did not confirm.
                    _confirmationRequests.Remove(GetConfirmationKey(order));
                    Debug.LogError($"[IAPHelper] Purchase confirmation failed for: {productId} - {failed.Details}");
                    Raise(nameof(IAPGlobalEvents.onPurchaseFailed), () => globalEvents.onPurchaseFailed?.Invoke($"{failed.Details}"));
                }
            }

            OnPurchaseConfirmed?.Invoke(order);
        }

        private void HandlePurchaseFailed(FailedOrder failedOrder)
        {
            if (IsAlreadyOwnedFailure(failedOrder))
            {
                // DuplicateTransaction ("Purchase has already been confirmed.") means the player already
                // owns the product. Grant the entitlement and report success instead of surfacing an error.
                var ownedProductId = GetOrderProductId(failedOrder);
                Debug.Log($"[IAPHelper] Purchase already confirmed for '{ownedProductId}' (DuplicateTransaction) - treating as already owned.");
                GrantEntitlementIfNeeded(ownedProductId, null);
                OnPurchaseConfirmed?.Invoke(failedOrder);
                Raise(nameof(IAPGlobalEvents.onPurchaseSuccess), () => globalEvents.onPurchaseSuccess?.Invoke(ownedProductId));
                return;
            }

            if (IsCancellation(failedOrder))
            {
                // The player closed the payment sheet (or the store cancelled the request). Nothing failed,
                // nothing was charged: log as information so it never reaches crash reporting as an error.
                string cancelledId = GetOrderProductId(failedOrder);
                Debug.Log($"[IAPHelper] Purchase cancelled for '{cancelledId}' ({failedOrder.Details}). No charge was made.");
                OnPurchaseFailed?.Invoke(failedOrder);
                OnPurchaseCancelled?.Invoke(cancelledId);
                Raise(nameof(IAPGlobalEvents.onPurchaseCancelled), () => globalEvents.onPurchaseCancelled?.Invoke());
                return;
            }

            if (failedOrder?.Details != null &&
                failedOrder.Details.IndexOf("Duplicate purchase attempted", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // Google Play refused a repeated request for a purchase that is still open. The first request keeps
                // going, so do not report a failure (it would also fail the pending PurchaseAsync). Not an error.
                Debug.LogWarning($"[IAPHelper] Store ignored a duplicate purchase request: {failedOrder.Details}");
                return;
            }

            if (IsStoreConnectionLost(failedOrder))
            {
                if (TryPurchaseAgainAfterReconnect(failedOrder))
                    return;

                // The Play Store service on the device is unavailable: not a defect, so no crash-reporter error.
                Debug.LogWarning($"[IAPHelper] Purchase failed, store connection lost: {failedOrder.FailureReason} - {failedOrder.Details}");
            }
            else if (IsPaymentRefused(failedOrder))
            {
                // The store refused the payment (no funds, card declined, billing not offered to this account). The
                // player is told through OnPurchaseFailed; it is not a defect, so no crash-reporter error.
                Debug.LogWarning($"[IAPHelper] Purchase refused by the store: {failedOrder.FailureReason} - {failedOrder.Details}");
            }
            else
            {
                Debug.LogError($"[IAPHelper] Purchase failed: {failedOrder.FailureReason} - {failedOrder.Details}");
            }

            ReportPurchaseFailed(failedOrder);
        }

        private void ReportPurchaseFailed(FailedOrder failedOrder)
        {
            OnPurchaseFailed?.Invoke(failedOrder);
            Raise(nameof(IAPGlobalEvents.onPurchaseFailed), () => globalEvents.onPurchaseFailed?.Invoke(failedOrder.FailureReason.ToString()));
        }

        /// <summary>
        /// True when the store itself refused the payment. Google Play reports a declined card or missing funds as
        /// BillingUnavailable, the same code it uses when billing is not available for the account or device.
        /// </summary>
        private static bool IsPaymentRefused(FailedOrder failed) =>
            failed != null &&
            (failed.FailureReason == PurchaseFailureReason.PaymentDeclined ||
             (!string.IsNullOrEmpty(failed.Details) &&
              failed.Details.IndexOf("BillingResponseCode = BillingUnavailable", StringComparison.OrdinalIgnoreCase) >= 0));

        /// <summary>
        /// True when Google Play refused the purchase because its billing service had dropped. The payment sheet
        /// never opened, so nothing was charged and the purchase can safely be started again.
        /// </summary>
        private static bool IsStoreConnectionLost(FailedOrder failed) =>
            !string.IsNullOrEmpty(failed?.Details) &&
            (failed.Details.IndexOf("ServiceDisconnected", StringComparison.OrdinalIgnoreCase) >= 0 ||
             failed.Details.IndexOf("Service connection is disconnected", StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary>Google Play reports one refused purchase twice, about a second apart; wait for both before retrying.</summary>
        private const float PurchaseRetryGraceSeconds = 2f;

        private const float PurchaseRetryConnectTimeoutSeconds = 15f;

        /// <summary>After a retry, a new connection failure is reported instead of retried for this long.</summary>
        private const float PurchaseRetryCooldownSeconds = 30f;

        private Coroutine _purchaseRetryRoutine;
        private float _purchaseRetryBlockedUntil;

        /// <summary>Reconnects and starts the purchase once more; false when the failure must be reported.</summary>
        private bool TryPurchaseAgainAfterReconnect(FailedOrder failedOrder)
        {
            // Second report of the failure that is already being handled.
            if (_purchaseRetryRoutine != null)
                return true;

            if (!isActiveAndEnabled || Time.realtimeSinceStartup < _purchaseRetryBlockedUntil)
                return false;

            string productId = GetOrderProductId(failedOrder);
            if (string.IsNullOrEmpty(productId) || productId == "unknown")
                productId = s_lastRequestedProductId;
            if (string.IsNullOrEmpty(productId))
                return false;

            Debug.LogWarning($"[IAPHelper] Store connection lost while purchasing '{productId}' ({failedOrder.Details}). Reconnecting and trying once more.");
            IsConnected = false;
            _purchaseRetryRoutine = StartCoroutine(ReconnectThenPurchase(productId, failedOrder));
            return true;
        }

        private IEnumerator ReconnectThenPurchase(string productId, FailedOrder failedOrder)
        {
            yield return new WaitForSecondsRealtime(PurchaseRetryGraceSeconds);

            _storeConnectAttempt = 0;
            if (!IsConnected)
                Initialize();

            // A new tap on the buy button meanwhile waits for the store by itself and starts the purchase.
            bool handledByNewRequest = _waitingForStore;
            float deadline = Time.realtimeSinceStartup + PurchaseRetryConnectTimeoutSeconds;
            while (!IsStoreReady && Time.realtimeSinceStartup < deadline)
            {
                yield return null;
                handledByNewRequest |= _waitingForStore;
            }

            _purchaseRetryRoutine = null;
            _purchaseRetryBlockedUntil = Time.realtimeSinceStartup + PurchaseRetryCooldownSeconds;

            if (handledByNewRequest)
                yield break;

            if (IsStoreReady)
            {
                Debug.Log($"[IAPHelper] Store reconnected; purchasing '{productId}' again.");
                Purchase(productId);
                yield break;
            }

            Debug.LogWarning($"[IAPHelper] Could not reconnect to the store to purchase '{productId}'.");
            ReportPurchaseFailed(failedOrder);
        }

        /// <summary>
        /// True when a store "failure" is really a cancellation, so it must not be surfaced as an error:
        /// iOS reports a dismissed payment sheet as <see cref="PurchaseFailureReason.Unknown"/> with the
        /// detail "Request Cancelled".
        /// </summary>
        private static bool IsCancellation(FailedOrder failed) =>
            failed != null &&
            (failed.FailureReason == PurchaseFailureReason.UserCancelled || IsCancellationError(failed.Details));

        /// <summary>
        /// Stems of the word "cancelled" in the languages the stores can localize their error strings to.
        /// The App Store returns <see cref="IStoreController.RestoreTransactions"/> errors in the device
        /// language (e.g. Russian "Запрос отменен" = "Request cancelled"), so an English-only check kept
        /// reporting a sheet the player dismissed as a real failure.
        /// </summary>
        private static readonly string[] CancellationErrorStems =
        {
            "cancel",      // en
            "отмен",       // ru (Запрос отменен / отменён)
            "скасован",    // uk
            "cancelad",    // es / pt
            "annul",       // fr / it
            "abgebrochen", // de
            "storniert",   // de
            "geannuleerd", // nl
            "anulow",      // pl
            "iptal",       // tr
            "megszakít",   // hu
            "zruš",        // cs
            "avbrut",      // sv / da / no
            "peruut",      // fi
            "ακυρ",        // el
            "anulat",      // ro
            "キャンセル",   // ja
            "취소",         // ko
            "取消",         // zh
            "إلغاء",       // ar
            "בוטל",        // he
            "ยกเลิก",      // th
            "hủy",         // vi
            "dibatalkan",  // id / ms
        };

        /// <summary>
        /// True when a store error string means the request was cancelled — the player dismissed the
        /// payment/restore sheet, or the store cancelled it. Apple words it "Request Canceled" (also
        /// "Request Cancelled"), and <see cref="IStoreController.RestoreTransactions"/> hands it over as a
        /// plain string instead of a <see cref="PurchaseFailureReason"/>. Callers must treat it as a no-op:
        /// nothing failed, nothing was charged and nothing is pending.
        /// </summary>
        public static bool IsCancellationError(string error)
        {
            if (string.IsNullOrEmpty(error)) return false;

            var lower = error.ToLowerInvariant();
            foreach (var stem in CancellationErrorStems)
                if (lower.Contains(stem)) return true;

            return false;
        }

        /// <summary>
        /// True when a store "failure" actually means the player already owns the product, so callers must
        /// treat it as success. <see cref="PurchaseFailureReason.DuplicateTransaction"/> is delivered by the
        /// stores as "Purchase has already been confirmed." when an order was already completed/confirmed.
        /// </summary>
        private static bool IsAlreadyOwnedFailure(FailedOrder failed) =>
            failed != null &&
            (failed.FailureReason == PurchaseFailureReason.DuplicateTransaction ||
             (!string.IsNullOrEmpty(failed.Details) &&
              failed.Details.IndexOf("Duplicate order", StringComparison.OrdinalIgnoreCase) >= 0));


        private void HandlePurchaseDeferred(DeferredOrder deferredOrder)
        {
            Debug.Log("[IAPHelper] Purchase deferred (awaiting approval, e.g. Ask-to-Buy).");
            OnPurchaseDeferred?.Invoke(deferredOrder);
            Raise(nameof(IAPGlobalEvents.onPurchaseDeferred), () => globalEvents.onPurchaseDeferred?.Invoke());
        }

        private void HandlePromotionalPurchaseIntercepted(Product product)
        {
            Debug.Log($"[IAPHelper] Apple promotional purchase intercepted: {product.definition.id}");
            try
            {
                OnPromotionalPurchaseIntercepted?.Invoke(product);
                Raise(nameof(IAPGlobalEvents.onPromotionalPurchaseIntercepted), () => globalEvents.onPromotionalPurchaseIntercepted?.Invoke(product.definition.id));
            }
            catch (Exception ex)
            {
                Debug.LogError($"[IAPHelper] Error in OnPromotionalPurchaseIntercepted callback: {ex.Message}");
            }

            // CRITICAL per Apple StoreKit guidelines: must call ContinuePromotionalPurchases() or purchase hangs
            _storeController.AppleStoreExtendedPurchaseService?.ContinuePromotionalPurchases();
        }

        private void HandleAppleEntitlementRevoked(string productId)
        {
            Debug.Log($"[IAPHelper] Entitlement revoked by store (refund/cancellation): {productId}");
            RevokeEntitlement(productId);
        }

        /// <summary>
        /// Fires <see cref="OnEntitlementRevoked"/> and the matching <see cref="ProductConfig.onEntitlementRevoked"/>
        /// UnityEvent for <paramref name="productId"/>, clears the per-session grant dedup cache, and clears the
        /// PlayerPrefs fallback key (if configured). Shared by the real store revocation path and the debug/QA
        /// revoke tools, so both notify the game exactly the same way.
        /// </summary>
        private void RevokeEntitlement(string productId)
        {
            _grantedProductIds.Remove(productId);

            var config = GetProductConfig(productId);
            if (config != null && !string.IsNullOrEmpty(config.playerPrefsFallbackKey))
            {
                try
                {
                    PlayerPrefs.DeleteKey(config.playerPrefsFallbackKey);
                    PlayerPrefs.Save();
                    Debug.Log($"[IAPHelper] PlayerPrefs fallback key deleted: {config.playerPrefsFallbackKey}");
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[IAPHelper] Error clearing fallback key on revocation for '{productId}': {ex.Message}");
                }
            }

            // 1. Per-product UnityEvent - connect game methods here directly in the Inspector with zero code.
            if (config != null)
            {
                try
                {
                    config.onEntitlementRevoked?.Invoke();
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[IAPHelper] Error invoking onEntitlementRevoked UnityEvent for '{productId}': {ex.Message}");
                }
            }

            // 2. Global C# event
            try
            {
                OnEntitlementRevoked?.Invoke(productId);
                Raise(nameof(IAPGlobalEvents.onEntitlementRevoked), () => globalEvents.onEntitlementRevoked?.Invoke(productId));
            }
            catch (Exception ex)
            {
                Debug.LogError($"[IAPHelper] Error in OnEntitlementRevoked callback: {ex.Message}");
            }
        }

        #endregion

        #region Entitlement Checking

        private void HandleCheckEntitlement(Entitlement entitlement)
        {
            Debug.Log($"[IAPHelper] Entitlement for '{entitlement.Product.definition.id}': {entitlement.Status}");
            OnCheckEntitlement?.Invoke(entitlement);
        }

        #endregion

        #region Public Methods - Queries & Entitlement

        #region Debug & QA — Entitlement Simulation

        /// <summary>
        /// [DEBUG / QA ONLY] Revokes a product entitlement locally for testing the restore flow.
        /// This does NOT contact the store or issue any refund — it only clears the local dedup cache
        /// and the PlayerPrefs fallback key (if configured), then fires <see cref="OnEntitlementRevoked"/>.
        ///
        /// After calling this, <see cref="HasPurchased"/> will return the store's live value only (no
        /// local cache). Call <see cref="FetchPurchases"/> or <see cref="DebugResetAndRestore"/> to
        /// re-trigger the automatic restore path and verify your <see cref="OnEntitlementGranted"/> handler.
        ///
        /// Note: if your game stores ownership in its own save file (e.g. SaveData.UnlockedGame) wired
        /// via <see cref="HasPurchasedFallback"/>, clearing it here won't affect that save — you need to
        /// reset it separately in your save system. This method fires <see cref="OnEntitlementRevoked"/>
        /// so you can hook a handler that resets your save too.
        /// </summary>
        public void DebugRevokeEntitlement(string productId)
        {
            if (!Application.isEditor && !Debug.isDebugBuild)
            {
                Debug.LogError("[IAPHelper] DebugRevokeEntitlement is only available in Editor and Development Builds.");
                return;
            }

            Debug.Log($"[IAPHelper] DEBUG: Revoking entitlement for '{productId}' (local cache + fallback key only).");

            // Fires OnEntitlementRevoked + the per-product UnityEvent so the game resets its own save state
            // exactly as it would for a real store revocation.
            RevokeEntitlement(productId);
        }

        /// <summary>
        /// [DEBUG / QA ONLY] Revokes the entitlement locally then immediately calls
        /// <see cref="FetchPurchases"/> to trigger the automatic restore path.
        /// If the product was genuinely purchased in the store, <see cref="OnEntitlementGranted"/>
        /// will fire again — confirming the full revoke → restore loop works correctly.
        /// </summary>
        public void DebugResetAndRestore(string productId)
        {
            if (!Application.isEditor && !Debug.isDebugBuild)
            {
                Debug.LogError("[IAPHelper] DebugResetAndRestore is only available in Editor and Development Builds.");
                return;
            }

            DebugRevokeEntitlement(productId);
            FetchPurchases();
            Debug.Log($"[IAPHelper] DEBUG: FetchPurchases triggered — watch for OnEntitlementGranted to re-fire for '{productId}'.");
        }

        #endregion

        public Product GetProduct(string productId)
        {
            if (!ProductsLoaded || _storeController == null)
                return null;

            var cachedProducts = _storeController.GetProducts();
            if (cachedProducts == null)
                return null;

            return cachedProducts.FirstOrDefault(p =>
                p.definition.id == productId ||
                p.uSku == productId ||
                (p.definition.storeSpecificId != null && p.definition.storeSpecificId == productId));
        }

        public ProductConfig GetProductConfig(string productId)
        {
            if (products == null || string.IsNullOrEmpty(productId))
                return null;

            return products.FirstOrDefault(p =>
                p != null && (
                    p.id == productId ||
                    p.googlePlayId == productId ||
                    p.appleId == productId ||
                    p.amazonId == productId));
        }

        public string GetPrice(string productId)
        {
            var product = GetProduct(productId);
            if (product != null && product.metadata != null && !string.IsNullOrEmpty(product.metadata.localizedPriceString))
                return product.metadata.localizedPriceString;

            var config = GetProductConfig(productId);
            return config?.priceFallback ?? string.Empty;
        }

        public string GetProductTitle(string productId)
        {
            var product = GetProduct(productId);
            if (product != null && product.metadata != null && !string.IsNullOrEmpty(product.metadata.localizedTitle))
                return product.metadata.localizedTitle;

            var config = GetProductConfig(productId);
            if (config != null && !string.IsNullOrEmpty(config.titleFallback))
                return config.titleFallback;

            return productId;
        }

        public string GetProductDescription(string productId)
        {
            var product = GetProduct(productId);
            if (product != null && product.metadata != null && !string.IsNullOrEmpty(product.metadata.localizedDescription))
                return product.metadata.localizedDescription;

            var config = GetProductConfig(productId);
            return config?.descriptionFallback ?? string.Empty;
        }

        public bool IsProductAvailable(string productId)
        {
            var product = GetProduct(productId);
            return product != null && product.availableToPurchase;
        }

        public bool HasPurchased(string productId) => TryGetOwnershipSource(productId, out _);

        /// <summary>
        /// Human-readable reason <see cref="HasPurchased"/> answers as it does ("owned via ..." or "not owned").
        /// Useful in logs: it tells a real store purchase apart from a local fallback.
        /// </summary>
        public string DescribeOwnership(string productId)
        {
            return TryGetOwnershipSource(productId, out var source) ? $"owned via {source}" : "not owned";
        }

        private bool TryGetOwnershipSource(string productId, out string source)
        {
            source = null;

            // A consumable is never "owned": Unity IAP keeps each confirmed consumable order in its purchase
            // cache, and counting it blocked buying the same pack a second time in a session.
            if (IsConsumable(productId))
                return false;

            if (_storeController != null)
            {
                var purchases = _storeController.GetPurchases();
                if (purchases != null)
                {
                    foreach (var order in purchases)
                    {
                        if (order is ConfirmedOrder confirmed)
                        {
                            if (confirmed.CartOrdered?.Items() != null)
                            {
                                foreach (var item in confirmed.CartOrdered.Items())
                                {
                                    if (item.Product != null && (item.Product.definition.id == productId || item.Product.uSku == productId))
                                    {
                                        source = "store confirmed order";
                                        return true;
                                    }
                                }
                            }

                            if (confirmed.Info?.PurchasedProductInfo != null)
                            {
                                foreach (var info in confirmed.Info.PurchasedProductInfo)
                                {
                                    if (info.productId == productId)
                                    {
                                        if (info.subscriptionInfo != null)
                                        {
                                            bool subscribed = info.subscriptionInfo.IsSubscribed() == Result.True;
                                            source = "store subscription info";
                                            return subscribed;
                                        }

                                        source = "store purchase info";
                                        return true;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // Check PlayerPrefs fallback key from product config if configured
            var config = GetProductConfig(productId);
            if (config != null && !string.IsNullOrEmpty(config.playerPrefsFallbackKey))
            {
                if (PlayerPrefs.GetInt(config.playerPrefsFallbackKey, 0) == 1)
                {
                    source = $"PlayerPrefs fallback key '{config.playerPrefsFallbackKey}'";
                    return true;
                }
            }

            if (HasPurchasedFallback != null && HasPurchasedFallback(productId))
            {
                source = "HasPurchasedFallback (game save)";
                return true;
            }

            return false;
        }

        /// <summary>One line per configured product with its current ownership, for logs.</summary>
        private string OwnershipSummary()
        {
            if (products == null || products.Count == 0)
                return "no products configured";

            return string.Join(" | ", products.Select(p => $"{p.id}: {DescribeOwnership(p.id)}"));
        }

        public void CheckEntitlement(string productId)
        {
            var product = GetProduct(productId);
            if (product == null)
            {
                Debug.LogWarning($"[IAPHelper] CheckEntitlement: product '{productId}' not found in cache.");
                return;
            }

            _storeController?.CheckEntitlement(product);
        }

        #endregion

        #region Public Methods - Restore & Store Extensions

        public void RestorePurchases(Action<bool, string> onComplete = null)
        {
            Debug.Log("[IAPHelper] Restoring purchases...");
            Raise(nameof(IAPGlobalEvents.onRestoreStarted), () => globalEvents.onRestoreStarted?.Invoke());

            var callerOnComplete = onComplete;
            onComplete = (success, error) =>
            {
                Debug.Log($"[IAPHelper] Restore finished: success={success}, error={error ?? "none"} | {OwnershipSummary()}");
                Raise(nameof(IAPGlobalEvents.onRestoreCompleted), () => globalEvents.onRestoreCompleted?.Invoke(success));
                callerOnComplete?.Invoke(success, error);
            };

            if (_storeController == null)
            {
                Debug.LogError("[IAPHelper] Cannot restore: StoreController is null.");
                onComplete(false, "StoreController not initialized");
                return;
            }

            if (Application.platform == RuntimePlatform.IPhonePlayer || Application.platform == RuntimePlatform.OSXPlayer)
            {
                _storeController.RestoreTransactions((success, error) =>
                {
                    if (success)
                        Debug.Log("[IAPHelper] RestoreTransactions completed successfully.");
                    else if (IsCancellationError(error))
                        // The player dismissed the App Store sheet, which iOS reports as the error string
                        // "Request Canceled". Nothing failed and nothing is pending, so this must not be
                        // reported as an error (it used to reach crash reporting as one).
                        Debug.Log($"[IAPHelper] Restore cancelled by the player ({error}). No error.");
                    else
                        Debug.LogError($"[IAPHelper] RestoreTransactions failed: {error}");

                    onComplete?.Invoke(success, error);
                });
            }
            else
            {
                RestoreByFetchingPurchases(onComplete);
            }
        }

        private const float RestoreFetchTimeoutSeconds = 15f;

        /// <summary>
        /// Non-Apple restore: fetch the owned purchases and report only once the store answered. Reporting
        /// right after calling <see cref="FetchPurchases"/> (which is asynchronous) made callers check
        /// <see cref="HasPurchased"/> before the orders existed, reading a real purchase as "none found".
        /// </summary>
        private void RestoreByFetchingPurchases(Action<bool, string> onComplete)
        {
            if (!IsConnected)
            {
                onComplete(false, "Store not connected");
                return;
            }

            bool finished = false;
            Action<Orders> onFetched = null;
            Action<string> onFetchFailed = null;

            void Finish(bool success, string error)
            {
                if (finished)
                    return;

                finished = true;
                OnPurchasesFetched -= onFetched;
                OnPurchasesFetchFailed -= onFetchFailed;
                onComplete(success, error);
            }

            onFetched = _ => Finish(true, null);
            onFetchFailed = message => Finish(false, message);

            OnPurchasesFetched += onFetched;
            OnPurchasesFetchFailed += onFetchFailed;

            FetchPurchases();
            StartCoroutine(RestoreFetchTimeout(() => Finish(false, "Timed out waiting for the store to return purchases")));
        }

        private IEnumerator RestoreFetchTimeout(Action onTimeout)
        {
            yield return new WaitForSecondsRealtime(RestoreFetchTimeoutSeconds);
            onTimeout();
        }

        /// <summary>
        /// Presents the Apple App Store code redemption sheet for promo/offer codes.
        /// Only functional on iOS/macOS; logs a warning on other platforms.
        /// </summary>
        public void PresentAppleCodeRedemptionSheet()
        {
            if (_storeController?.AppleStoreExtendedPurchaseService != null)
            {
                _storeController.AppleStoreExtendedPurchaseService.PresentCodeRedemptionSheet();
            }
            else
            {
                Debug.LogWarning("[IAPHelper] PresentCodeRedemptionSheet is only available on Apple platforms.");
            }
        }

        #endregion

        #region Helpers

        private static string GetOrderProductId(Order order)
        {
            if (order == null)
                return "unknown";

            var cartItem = order.CartOrdered?.Items()?.FirstOrDefault();
            if (cartItem?.Product != null)
            {
                return cartItem.Product.definition.id ?? cartItem.Product.uSku;
            }

            var productInfo = order.Info?.PurchasedProductInfo?.FirstOrDefault();
            if (productInfo != null)
            {
                return productInfo.productId;
            }

            // A cancelled/failed order often carries no cart (the sheet never reached the store): fall back to
            // the product the player asked for, so UI waiting on that id is always released.
            return string.IsNullOrEmpty(s_lastRequestedProductId) ? "unknown" : s_lastRequestedProductId;
        }

        #endregion
    }

    [Serializable]
    public class ProductConfig
    {
        [Tooltip("Unique product identifier (e.g. unlockfullgame, coins_100, no_ads). Matches store SKU unless overridden below.")]
        public string id = "unlockfullgame";

        [Tooltip("Product type: Consumable (repeatable like coins), NonConsumable (permanent like unlock game or remove ads), or Subscription.")]
        public ProductType type = ProductType.NonConsumable;

        [Tooltip("Google Play product ID if different from main ID.")]
        public string googlePlayId = "";

        [Tooltip("Apple App Store product ID if different from main ID.")]
        public string appleId = "";

        [Tooltip("Amazon Appstore product ID if different from the main ID. Leave empty to use the main ID.")]
        public string amazonId = "";

        [Tooltip("Fallback title displayed when offline, in Editor, or before store metadata loads.")]
        public string titleFallback = "";

        [Tooltip("Fallback description displayed when offline or in Editor.")]
        [TextArea(2, 4)]
        public string descriptionFallback = "";

        [Tooltip("Fallback localized price string (e.g. '$2.99') used when offline or in Editor.")]
        public string priceFallback = "";

        [Tooltip("Optional PlayerPrefs key. If set, saved as '1' automatically upon purchase/restore and checked by HasPurchased.")]
        public string playerPrefsFallbackKey = "";

        [Tooltip("Dispatched when this product is granted (live purchase or restore). Connect game methods here directly in the Inspector with zero code!")]
        public UnityEngine.Events.UnityEvent onEntitlementGranted = new UnityEngine.Events.UnityEvent();

        [Tooltip("Dispatched when this product's entitlement is revoked (refund, family sharing cancellation, or a debug revoke). Connect game methods here directly in the Inspector with zero code!")]
        public UnityEngine.Events.UnityEvent onEntitlementRevoked = new UnityEngine.Events.UnityEvent();
    }

    /// <summary>
    /// Every IAPHelper event exposed as an Inspector UnityEvent, grouped by stage. String arguments are
    /// the product id (or the error/reason text for failures). Per-product reactions live on
    /// <see cref="ProductConfig"/> (onEntitlementGranted / onEntitlementRevoked).
    /// </summary>
    [Serializable]
    public class IAPGlobalEvents
    {
        [Header("Store connection")]
        public UnityEngine.Events.UnityEvent onInitialized = new UnityEngine.Events.UnityEvent();
        [Tooltip("Argument: error message.")]
        public UnityEngine.Events.UnityEvent<string> onConnectionFailed = new UnityEngine.Events.UnityEvent<string>();

        [Header("Products & owned purchases")]
        public UnityEngine.Events.UnityEvent onProductsFetched = new UnityEngine.Events.UnityEvent();
        [Tooltip("Argument: failure reason.")]
        public UnityEngine.Events.UnityEvent<string> onProductsFetchFailed = new UnityEngine.Events.UnityEvent<string>();
        public UnityEngine.Events.UnityEvent onPurchasesFetched = new UnityEngine.Events.UnityEvent();
        [Tooltip("Argument: failure message.")]
        public UnityEngine.Events.UnityEvent<string> onPurchasesFetchFailed = new UnityEngine.Events.UnityEvent<string>();

        [Header("Purchase")]
        [Tooltip("Argument: product id. Fired when the store reports the purchase as pending, before it is confirmed.")]
        public UnityEngine.Events.UnityEvent<string> onPurchasePending = new UnityEngine.Events.UnityEvent<string>();
        [Tooltip("Argument: product id. Fired once the store confirmed the purchase.")]
        public UnityEngine.Events.UnityEvent<string> onPurchaseSuccess = new UnityEngine.Events.UnityEvent<string>();
        [Tooltip("Argument: failure reason. Not fired when the player cancels (see onPurchaseCancelled).")]
        public UnityEngine.Events.UnityEvent<string> onPurchaseFailed = new UnityEngine.Events.UnityEvent<string>();
        public UnityEngine.Events.UnityEvent onPurchaseCancelled = new UnityEngine.Events.UnityEvent();
        [Tooltip("Awaiting approval (e.g. Ask-to-Buy).")]
        public UnityEngine.Events.UnityEvent onPurchaseDeferred = new UnityEngine.Events.UnityEvent();
        [Tooltip("Argument: product id. Apple promotional purchase intercepted.")]
        public UnityEngine.Events.UnityEvent<string> onPromotionalPurchaseIntercepted = new UnityEngine.Events.UnityEvent<string>();

        [Header("Restore")]
        public UnityEngine.Events.UnityEvent onRestoreStarted = new UnityEngine.Events.UnityEvent();
        [Tooltip("Argument: true if the restore succeeded.")]
        public UnityEngine.Events.UnityEvent<bool> onRestoreCompleted = new UnityEngine.Events.UnityEvent<bool>();

        [Header("Entitlement (any product)")]
        [Tooltip("Argument: product id. Live purchase or restore. For one specific product, use its own onEntitlementGranted.")]
        public UnityEngine.Events.UnityEvent<string> onEntitlementGranted = new UnityEngine.Events.UnityEvent<string>();
        [Tooltip("Argument: product id. Refund or revoke.")]
        public UnityEngine.Events.UnityEvent<string> onEntitlementRevoked = new UnityEngine.Events.UnityEvent<string>();
    }

    public class PurchaseResult
    {
        public bool IsSuccess { get; set; }
        public bool IsAlreadyOwned { get; set; }

        /// <summary>When <see cref="IsAlreadyOwned"/>: where the ownership came from ("store confirmed order", "game save"...).</summary>
        public string OwnershipSource { get; set; }
        public string ProductId { get; set; }
        public ConfirmedOrder ConfirmedOrder { get; set; }
        public PurchaseFailureReason? FailureReason { get; set; }
        public string ErrorMessage { get; set; }
    }
}

/// <summary>
/// Backward compatibility wrapper in the global namespace.
/// </summary>
public class IAPHelper : Wagenheimer.IAPHelper.IAPHelper
{
}
