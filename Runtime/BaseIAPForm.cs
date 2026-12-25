using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using TMPro;

using UnityEngine;
using UnityEngine.Purchasing;

namespace Wagenheimer.IAPHelper
{
    /// <summary>
    /// Reusable base UI form for In-App Purchases. Decoupled from specific third-party localization
    /// or tweening libraries, with built-in fallback hooks for I2 Localization and custom error dialogs.
    /// </summary>
    public abstract class BaseIAPForm : MonoBehaviour
    {
        #region Static Hooks

        /// <summary>
        /// Optional custom localization hook (e.g. key => LocalizationManager.GetTranslation(key)).
        /// </summary>
        public static Func<string, string> LocalizationResolver;

        /// <summary>
        /// Optional hook for routing error messages to a game-specific dialog (e.g. msg => Main.main.formError.ShowError(msg)).
        /// </summary>
        public static Action<string> OnShowErrorNotification;

        /// <summary>
        /// Optional hook for routing SUCCESS/INFO messages (purchase completed, purchases restored, "you already own this")
        /// to a game-specific popup (e.g. msg => Main.main.formError.ShowSuccess(msg)). Without it those messages are only
        /// logged and the form simply closes, which looks like the purchase "disappeared".
        /// </summary>
        public static Action<string> OnShowSuccessNotification;

        #endregion

        #region Inspector Fields

        [Header("UI Elements")]
        public TextMeshProUGUI labelPrice;
        public RectTransform btRestorePurchases;
        public CanvasGroup PleaseWait;

        [Header("Settings")]
        public string productId;

        [Header("Animation")]
        public float fadeInDuration = 0.3f;
        public float fadeOutDuration = 0.3f;

        #endregion

        #region Private Fields

        protected IAPHelper _iapHelper;
        private bool _isPurchasing;
        private Coroutine _fadeCoroutine;

        #endregion

        #region Unity Lifecycle

        protected virtual async void OnEnable()
        {
            try
            {
                IAPLog.Info($"[{GetType().Name}] Initializing form...");

                ConfigureRestoreButton();
                await InitializeIAPAndLoadPrice();
            }
            catch (Exception ex)
            {
                IAPLog.Error($"[{GetType().Name}] Error in OnEnable: {ex.Message}\n{ex.StackTrace}");
                ShowError(Translate("error"));
            }
        }

        protected virtual void OnDisable()
        {
            HidePleaseWait();
            _isPurchasing = false;
        }

        #endregion

        #region Initialization

        protected virtual async Task InitializeIAPAndLoadPrice()
        {
            _iapHelper = IAPHelper.Instance;

            if (_iapHelper == null)
            {
                IAPLog.Error($"[{GetType().Name}] IAPHelper not found!");
                SetPriceText(Translate("iapnotready"));
                return;
            }

            SetPriceText(Translate("loading"));

            var ready = await _iapHelper.EnsureInitializedAsync();
            if (!ready)
            {
                SetPriceText(Translate("iapnotready"));
                return;
            }

            var product = _iapHelper.GetProduct(productId);
            string price = _iapHelper.GetPrice(productId);

            if (product == null && string.IsNullOrEmpty(price))
            {
                SetPriceText(Translate("productnotfound"));
                return;
            }

            if (_iapHelper.HasPurchased(productId))
            {
                IAPLog.Info($"[{GetType().Name}] Product already owned: {productId}");
                SetPriceText(Translate("purchased"));
                OnProductAlreadyOwned();
                return;
            }

            SetPriceText(!string.IsNullOrEmpty(price) ? price : (product?.metadata?.localizedPriceString ?? ""));
            IAPLog.Info($"[{GetType().Name}] Product: {productId} - Price: {price}");
        }

        protected virtual void ConfigureRestoreButton()
        {
            if (btRestorePurchases == null)
                return;

            bool showRestore = Application.platform == RuntimePlatform.IPhonePlayer ||
                              Application.platform == RuntimePlatform.OSXPlayer;

            btRestorePurchases.gameObject.SetActive(showRestore);
        }

        protected virtual void SetPriceText(string text)
        {
            if (labelPrice != null)
                labelPrice.text = text;
        }

        protected virtual void OnProductAlreadyOwned()
        {
            IAPLog.Info($"[{GetType().Name}] Product already owned by the user.");
        }

        #endregion

        #region Purchase Flow

        public virtual async void BuyNow()
        {
            if (_isPurchasing)
            {
                IAPLog.Warning($"[{GetType().Name}] Purchase already in progress.");
                return;
            }

            _iapHelper ??= IAPHelper.Instance;
            var ready = await _iapHelper.EnsureInitializedAsync();

            if (!ready)
            {
                IAPLog.Error($"[{GetType().Name}] IAP not initialized.");
                ShowError(Translate("iapnotready"));
                return;
            }

            try
            {
                IAPLog.Info($"[{GetType().Name}] Starting purchase: {productId}");

                _isPurchasing = true;
                ShowPleaseWait();

                var result = await _iapHelper.PurchaseAsync(productId, GrantPurchasedContent);

                HidePleaseWait();
                _isPurchasing = false;

                if (result.IsSuccess || result.IsAlreadyOwned)
                {
                    // Content was already granted via the PurchaseAsync onGrantContent callback
                    // (fired from OnEntitlementGranted); don't grant a second time here.
                    // An item the player ALREADY owned is not a new purchase: say so explicitly (no new charge),
                    // otherwise the form just closes and the player cannot tell what happened.
                    if (result.IsAlreadyOwned)
                    {
                        IAPLog.Info($"[{GetType().Name}] {productId} was already owned ({result.OwnershipSource ?? "unknown source"}); no store purchase was started.");
                        ShowSuccess(Translate("alreadyownedmsg"));
                    }
                    else
                    {
                        ShowSuccess(Translate("purchasecompleted"));
                    }

                    OnPurchaseSuccess();
                    return;
                }

                if (result.FailureReason == PurchaseFailureReason.UserCancelled)
                {
                    IAPLog.Info($"[{GetType().Name}] User cancelled the purchase.");
                    return;
                }

                IAPLog.Warning($"[{GetType().Name}] Purchase of {productId} failed: {result.FailureReason ?? PurchaseFailureReason.Unknown}");
                string errorMsg = GetErrorMessage(result.FailureReason ?? PurchaseFailureReason.Unknown);
                ShowError(errorMsg);
            }
            catch (Exception ex)
            {
                IAPLog.Error($"[{GetType().Name}] Error while purchasing: {ex.Message}");
                _isPurchasing = false;
                HidePleaseWait();
                ShowError(Translate("purchasefailed"));
            }
        }

        protected abstract void GrantPurchasedContent();

        protected virtual void OnPurchaseSuccess()
        {
            IAPLog.Info($"[{GetType().Name}] Purchase completed successfully!");
        }

        /// <summary>
        /// Called once after a user-triggered Restore found this form's product and
        /// <see cref="GrantPurchasedContent"/> ran. Override to close the dialog or refresh the UI.
        /// Unlike <see cref="OnProductAlreadyOwned"/>, it is NOT called when the form opens with the
        /// product already owned, so it is safe to close the form here.
        /// </summary>
        protected virtual void OnRestoreSuccess()
        {
            IAPLog.Info($"[{GetType().Name}] Purchase restored successfully!");
        }

        #endregion

        #region Restore Purchases

        public virtual async void RestorePurchases()
        {
            if (_isPurchasing)
            {
                IAPLog.Warning($"[{GetType().Name}] Operation already in progress.");
                return;
            }

            _iapHelper ??= IAPHelper.Instance;
            var ready = await _iapHelper.EnsureInitializedAsync();

            if (!ready)
            {
                ShowError(Translate("iapnotready"));
                return;
            }

            try
            {
                _isPurchasing = true;
                ShowPleaseWait();

                _iapHelper.RestorePurchases((success, error) =>
                {
                    HidePleaseWait();
                    _isPurchasing = false;

                    if (success)
                    {
                        if (_iapHelper.HasPurchased(productId))
                        {
                            CompleteRestore();
                        }
                        else if (isActiveAndEnabled)
                        {
                            // Apple delivers the restored order asynchronously AFTER RestoreTransactions
                            // returns; give it a moment before declaring "nothing found".
                            StartCoroutine(WaitForRestoreThenReport());
                        }
                        else
                        {
                            ShowInfo(Translate("nopreviouspurchasefound"));
                        }
                    }
                    else
                    {
                        if (IAPHelper.IsCancellationError(error))
                        {
                            // The player closed the store sheet, so nothing failed: stay silent, exactly like a
                            // cancelled purchase does (see the UserCancelled branch of the purchase flow).
                            // Reporting it as an error showed "Failed to restore purchases." for an action the
                            // player took himself, and pushed it to crash reporting as an error.
                            IAPLog.Info($"[{GetType().Name}] Restore cancelled by the player.");
                        }
                        else
                        {
                            ShowError(Translate("restorefailed"));
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                IAPLog.Error($"[{GetType().Name}] Error while restoring: {ex.Message}");
                _isPurchasing = false;
                HidePleaseWait();
                ShowError(Translate("restorefailed"));
            }
        }

        /// <summary>How long to wait for the store to deliver a restored order before reporting "none found".</summary>
        private const float RestoreGraceSeconds = 3f;

        /// <summary>
        /// Waits (up to <see cref="RestoreGraceSeconds"/>) for a just-restored order to be granted, then
        /// reports success; otherwise reports that no previous purchase was found.
        /// </summary>
        private IEnumerator WaitForRestoreThenReport()
        {
            float deadline = Time.unscaledTime + RestoreGraceSeconds;
            while (Time.unscaledTime < deadline)
            {
                if (_iapHelper != null && _iapHelper.HasPurchased(productId))
                {
                    CompleteRestore();
                    yield break;
                }
                yield return null;
            }

            ShowInfo(Translate("nopreviouspurchasefound"));
        }

        private void CompleteRestore()
        {
            GrantPurchasedContent();
            ShowSuccess(Translate("purchaserestored"));
            OnProductAlreadyOwned();
            OnRestoreSuccess();
        }

        #endregion

        #region UI Feedback & Animation

        protected virtual void ShowPleaseWait()
        {
            if (PleaseWait == null) return;

            PleaseWait.gameObject.SetActive(true);
            Fade(PleaseWait, 1f, fadeInDuration);
        }

        protected virtual void HidePleaseWait()
        {
            if (PleaseWait == null) return;

            Fade(PleaseWait, 0f, fadeOutDuration, () =>
            {
                if (PleaseWait != null)
                    PleaseWait.gameObject.SetActive(false);
            });
        }

        private void Fade(CanvasGroup cg, float targetAlpha, float duration, Action onComplete = null)
        {
            if (cg == null) return;

            if (_fadeCoroutine != null)
                StopCoroutine(_fadeCoroutine);

            if (gameObject.activeInHierarchy)
            {
                _fadeCoroutine = StartCoroutine(DoFade(cg, targetAlpha, duration, onComplete));
            }
            else
            {
                cg.alpha = targetAlpha;
                onComplete?.Invoke();
            }
        }

        private IEnumerator DoFade(CanvasGroup cg, float targetAlpha, float duration, Action onComplete)
        {
            float startAlpha = cg.alpha;
            float elapsed = 0f;

            while (elapsed < duration)
            {
                elapsed += Time.unscaledDeltaTime;
                cg.alpha = Mathf.Lerp(startAlpha, targetAlpha, elapsed / duration);
                yield return null;
            }

            cg.alpha = targetAlpha;
            onComplete?.Invoke();
        }

        protected virtual void ShowSuccess(string message)
        {
            if (OnShowSuccessNotification != null)
            {
                IAPLog.Info($"[{GetType().Name}] SUCCESS shown to the player via popup hook: {message}");
                OnShowSuccessNotification.Invoke(message);
            }
            else
            {
                IAPLog.Info($"[{GetType().Name}] SUCCESS (console only, OnShowSuccessNotification is not set): {message}");
            }
        }

        // The popup text is translated and is only the consequence: the cause was already logged, as an error when it is
        // one. A second error here created one crash-reporter issue per language (STORM-TALE-2-7).
        protected virtual void ShowError(string message)
        {
            if (OnShowErrorNotification != null)
            {
                IAPLog.Warning($"[{GetType().Name}] ERROR shown to the player via popup hook: {message}");
                OnShowErrorNotification.Invoke(message);
            }
            else
            {
                IAPLog.Warning($"[{GetType().Name}] ERROR (console only, OnShowErrorNotification is not set): {message}");
            }
        }

        /// <summary>
        /// Shows a message that is NOT a failure (e.g. "no previous purchase found" after a restore that
        /// legitimately found nothing). It uses the same popup hook so the player still sees it, but is
        /// logged as information - a restore with nothing to restore is not an error and must not be
        /// reported as one.
        /// </summary>
        protected virtual void ShowInfo(string message)
        {
            if (OnShowErrorNotification != null)
            {
                IAPLog.Info($"[{GetType().Name}] INFO shown to the player via popup hook: {message}");
                OnShowErrorNotification.Invoke(message);
            }
            else
            {
                IAPLog.Info($"[{GetType().Name}] INFO (console only, OnShowErrorNotification is not set): {message}");
            }
        }

        #endregion

        #region Localization Helper

        protected static string Translate(string key)
        {
            var text = TryTranslate(key);
            if (!string.IsNullOrEmpty(text))
            {
                IAPLog.Info($"[BaseIAPForm] Translate('{key}') = '{text}'");
                return text;
            }

            IAPLog.Warning($"[BaseIAPForm] No translation for '{key}' (set BaseIAPForm.LocalizationResolver or add the term to I2 Localization): showing the raw key.");
            return key;
        }

        /// <summary>
        /// The translation of <paramref name="key"/> through <see cref="LocalizationResolver"/>, then I2 Localization
        /// (found by reflection in any loaded assembly); null when neither knows the key. Used by the IAP UI components
        /// so a field can hold either an I2 term key or plain text: plain text simply has no translation.
        /// </summary>
        public static string TryTranslate(string key)
        {
            if (string.IsNullOrEmpty(key))
                return null;

            if (LocalizationResolver != null)
            {
                try
                {
                    var custom = LocalizationResolver(key);
                    if (!string.IsNullOrEmpty(custom))
                        return custom;
                }
                catch (Exception ex)
                {
                    IAPLog.Error($"[BaseIAPForm] LocalizationResolver threw for '{key}': {ex.Message}");
                }
            }

            var method = I2TranslationMethod();
            if (method == null)
                return null;

            try
            {
                // I2's GetTranslation has optional parameters: fill them with their defaults.
                var args = new object[method.GetParameters().Length];
                args[0] = key;
                for (int i = 1; i < args.Length; i++)
                    args[i] = Type.Missing;

                var text = method.Invoke(null, BindingFlags.Default, null, args, null) as string;
                return string.IsNullOrEmpty(text) ? null : text;
            }
            catch (Exception ex)
            {
                IAPLog.Error($"[BaseIAPForm] I2 translation failed for '{key}': {ex.Message}");
                return null;
            }
        }

        private static MethodInfo _i2Translate;
        private static bool _i2Resolved;

        // I2 can live in Assembly-CSharp, Assembly-CSharp-firstpass or its own asmdef, so every loaded assembly is searched once.
        private static MethodInfo I2TranslationMethod()
        {
            if (_i2Resolved)
                return _i2Translate;

            _i2Resolved = true;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var locType = assembly.GetType("I2.Loc.LocalizationManager");
                if (locType == null)
                    continue;

                _i2Translate = FindTranslationMethod(locType, "GetTranslation")
                               ?? FindTranslationMethod(locType, "GetTermTranslation");
                break;
            }

            return _i2Translate;
        }

        private static MethodInfo FindTranslationMethod(Type type, string name)
        {
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name != name || m.ReturnType != typeof(string))
                    continue;

                var ps = m.GetParameters();
                if (ps.Length == 0 || ps[0].ParameterType != typeof(string))
                    continue;

                bool restOptional = true;
                for (int i = 1; i < ps.Length; i++)
                    restOptional &= ps[i].IsOptional;

                if (restOptional)
                    return m;
            }

            return null;
        }

        protected virtual string GetErrorMessage(PurchaseFailureReason reason)
        {
            string termKey = reason switch
            {
                PurchaseFailureReason.PurchasingUnavailable => "purchasingunavailable",
                PurchaseFailureReason.ExistingPurchasePending => "purchasepending",
                PurchaseFailureReason.ProductUnavailable => "productunavailable",
                PurchaseFailureReason.SignatureInvalid => "signatureinvalid",
                PurchaseFailureReason.UserCancelled => "purchasecancelled",
                PurchaseFailureReason.PaymentDeclined => "paymentdeclined",
                PurchaseFailureReason.DuplicateTransaction => "duplicatetransaction",
                _ => "purchasefailed"
            };

            return Translate(termKey);
        }

        #endregion
    }
}

/// <summary>
/// Backward compatibility wrapper in the global namespace.
/// </summary>
public abstract class BaseIAPForm : Wagenheimer.IAPHelper.BaseIAPForm
{
}
