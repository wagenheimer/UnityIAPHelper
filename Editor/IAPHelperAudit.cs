using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

using UnityEditor;
using UnityEditor.PackageManager;

using UnityEngine;
using UnityEngine.SceneManagement;

namespace Wagenheimer.IAPHelper.Editor
{
    public enum AuditSeverity
    {
        Pass,
        Info,
        Warning,
        Fail
    }

    public struct AuditResult
    {
        public string Category;
        public string Title;
        public AuditSeverity Severity;
        public string Detail;
        public string FixHint;

        /// <summary>
        /// Ready-to-paste task for an AI coding agent, built from this finding: the reason, the
        /// evidence, and the expected automatic fix. Populated for every actionable result
        /// (Fail, Warning, and Info that carries a fix hint); empty for Pass results.
        /// </summary>
        public string Prompt;
    }

    /// <summary>
    /// Static, headless-friendly project audit for IAP Helper setup. Scans the CONSUMING project
    /// (prefabs, scenes under Assets/, and C# source under Assets/) for the configuration mistakes that
    /// most commonly cause the "bought the game but ads/gates never lift" class of bug: mismatched product
    /// IDs between <see cref="IAPHelper"/> and <see cref="BaseIAPForm"/>, missing catalog entries, no local
    /// fallback/restore wiring, or an outdated package version that lacks the persistent grant/confirm fix.
    /// </summary>
    /// <remarks>
    /// Runnable from an automated/CI context (including AI coding agents) via Unity batch mode:
    /// <code>
    /// Unity -batchmode -quit -projectPath "&lt;project&gt;" -logFile - \
    ///   -executeMethod Wagenheimer.IAPHelper.Editor.IAPHelperAudit.RunHeadlessAndLog
    /// </code>
    /// The full checklist (including the parts that cannot be verified from source, like the store
    /// consoles) lives in <c>IAP-CHECKLIST.md</c> at the package root.
    /// </remarks>
    public static class IAPHelperAudit
    {
        [MenuItem("Tools/Wagenheimer/IAP Helper/Verify Setup...", priority = 23)]
        public static void OpenWindow()
        {
            IAPHelperDashboardWindow.OpenAuditTab();
        }

        /// <summary>
        /// Runs the audit and writes a Markdown report to the Console/log. Intended for
        /// <c>-executeMethod</c> batch-mode invocation from CI or from an AI agent that has shell
        /// access to the Unity Editor but not to the running Editor UI.
        /// </summary>
        public static void RunHeadlessAndLog()
        {
            var results = RunAudit();
            Debug.Log(ToMarkdown(results));

            if (results.Any(r => r.Severity == AuditSeverity.Fail))
                EditorApplication.Exit(1);
        }

        public static List<AuditResult> RunAudit()
        {
            var results = new List<AuditResult>();

            AuditPurchasingPackage(results);

            var helperInstances = FindAllComponents<IAPHelper>();
            var formInstances = FindAllComponents<BaseIAPForm>();
            var buttonInstances = FindAllComponents<UI.IAPProductButton>();
            // Presence checks ("is a restore wired anywhere?", "is Codeless IAP in the project?") read every script;
            // findings that point at one file to fix read only the project's own code (Project Settings → Wagenheimer → Scan Scope).
            var csFiles = SafeGetAllScripts();
            var ownedFiles = csFiles.Where(f => ScanScopeBridge.IsOwned(ToProjectRelativePath(f))).ToList();

            var runtimeAddComponentSites = FindRuntimeAddComponentSites(ownedFiles);
            var explicitProductsOverrideSites = FindProductsOverrideSites(ownedFiles);

            var effectiveCatalogIds = AuditHelperInstances(
                results, helperInstances, runtimeAddComponentSites, explicitProductsOverrideSites);

            AuditFormAndButtonInstances(results, formInstances, buttonInstances);
            AuditProductIdCrossReference(results, formInstances, buttonInstances, effectiveCatalogIds);
            AuditSourceWiring(results, csFiles, helperInstances);
            AuditErrorDialogWiring(results, csFiles, formInstances);
            var restoreButtons = FindAllComponents<UI.IAPRestoreButton>();
            AuditRestoreFlow(results, csFiles, ownedFiles, formInstances, restoreButtons);
            IAPEventWiringCheck.Audit(results,
                formInstances.Select(f => (Component)f.Component)
                    .Concat(buttonInstances.Select(b => (Component)b.Component))
                    .Concat(restoreButtons.Select(r => (Component)r.Component))
                    .Concat(helperInstances.Select(h => (Component)h.Component)));
            AuditPackageVersion(results);
            AuditLegacyCodeless(results, csFiles);
            AuditLocalization(results);

            AttachPrompts(results);

            return results;
        }

        /// <summary>
        /// Verifies that every term <see cref="BaseIAPForm"/> looks up at runtime exists in the project's
        /// I2 Localization source. A missing key is shown to the player as the raw key, so this is a
        /// Warning with a one-click fix in the Store Checklist tab.
        /// </summary>
        private static void AuditLocalization(List<AuditResult> results)
        {
            if (!IAPLocalization.IsAvailable)
            {
                results.Add(new AuditResult
                {
                    Category = "Localization",
                    Title = "I2 Localization not detected",
                    Severity = AuditSeverity.Info,
                    Detail = "IAPHelper shows player-facing texts through BaseIAPForm. Without I2 (or a custom LocalizationResolver) the raw keys are shown.",
                    FixHint = "Install I2 Localization and set BaseIAPForm.LocalizationResolver = key => LocalizationManager.GetTranslation(key), or accept the built-in fallbacks."
                });
                return;
            }

            var missing = IAPLocalization.MissingKeys();
            if (missing.Count == 0)
            {
                results.Add(new AuditResult
                {
                    Category = "Localization",
                    Title = "All IAPHelper translation terms exist in I2",
                    Severity = AuditSeverity.Pass,
                    Detail = $"{IAPLocalization.Terms.Length} IAPHelper terms found in the project's I2 source."
                });
                return;
            }

            results.Add(new AuditResult
            {
                Category = "Localization",
                Title = $"{missing.Count} IAPHelper translation term(s) missing in I2",
                Severity = AuditSeverity.Warning,
                Detail = "Missing: " + string.Join(", ", missing) + ". A missing key is shown to the player as the raw key (e.g. \"purchasefailed\").",
                FixHint = "Open Dashboard > Store Checklist and click \"Create missing term(s) in I2\" (or add the terms manually to your I2 source)."
            });
        }

        /// <summary>
        /// Fills <see cref="AuditResult.Prompt"/> for every finding an AI agent could act on, so the
        /// dashboard can offer a one-click "Copy AI prompt" per warning/error (and for informational
        /// findings that still carry a concrete fix hint).
        /// </summary>
        private static void AttachPrompts(List<AuditResult> results)
        {
            for (int i = 0; i < results.Count; i++)
            {
                var r = results[i];
                if (!ShouldPrompt(r))
                    continue;

                r.Prompt = BuildPrompt(r);
                results[i] = r;
            }
        }

        private static bool ShouldPrompt(AuditResult r) =>
            r.Severity == AuditSeverity.Fail
            || r.Severity == AuditSeverity.Warning
            || (r.Severity == AuditSeverity.Info && !string.IsNullOrEmpty(r.FixHint));

        #region Checks

        private static void AuditPurchasingPackage(List<AuditResult> results)
        {
            var listRequest = Client.List(true, false);
            while (!listRequest.IsCompleted)
            {
                // Synchronous wait is acceptable here: this only runs from an explicit user/CI action,
                // never on the hot path, and Client.List(offlineMode:true) resolves near-instantly.
                System.Threading.Thread.Sleep(10);
            }

            if (listRequest.Status != StatusCode.Success)
            {
                results.Add(new AuditResult
                {
                    Category = "Unity Purchasing",
                    Title = "Could not list installed packages",
                    Severity = AuditSeverity.Warning,
                    Detail = listRequest.Error?.message ?? "Unknown error querying the Package Manager.",
                    FixHint = "Re-run while the Package Manager is idle (not in the middle of an add/remove operation)."
                });
                return;
            }

            var purchasing = listRequest.Result.FirstOrDefault(p => p.name == "com.unity.purchasing");
            if (purchasing == null)
            {
                results.Add(new AuditResult
                {
                    Category = "Unity Purchasing",
                    Title = "com.unity.purchasing is not installed",
                    Severity = AuditSeverity.Fail,
                    Detail = "IAPHelper depends on the official Unity IAP v5+ package.",
                    FixHint = "Window > Package Manager > Unity Registry > In App Purchasing, install version 5.4.3 or later."
                });
                return;
            }

            var minVersion = new Version(5, 4, 3);
            var installedVersionOk = Version.TryParse(purchasing.version, out var installedVersion) && installedVersion >= minVersion;

            results.Add(new AuditResult
            {
                Category = "Unity Purchasing",
                Title = $"com.unity.purchasing {purchasing.version} installed",
                Severity = installedVersionOk ? AuditSeverity.Pass : AuditSeverity.Fail,
                Detail = installedVersionOk
                    ? "Version compatible with the Pending -> Confirm flow (StoreController v5)."
                    : $"Version {purchasing.version} predates the minimum supported version (5.4.3). The v5 API (StoreController, Orders, PendingOrder) may not exist in this version.",
                FixHint = installedVersionOk ? null : "Update via Window > Package Manager > In App Purchasing > Update."
            });
        }

        /// <returns>
        /// The effective set of product IDs known to be in some catalog, used by
        /// <see cref="AuditProductIdCrossReference"/>. Combines catalogs read from serialized components with
        /// IDs found via static source scanning (see remarks on the "no serialized instance" fallback below).
        /// </returns>
        private static HashSet<string> AuditHelperInstances(
            List<AuditResult> results,
            List<FoundComponent<IAPHelper>> helperInstances,
            List<string> runtimeAddComponentSites,
            List<string> explicitProductsOverrideSites)
        {
            var catalogIds = new HashSet<string>();

            if (helperInstances.Count == 0)
            {
                if (runtimeAddComponentSites.Count > 0)
                {
                    // IAPHelper is instantiated purely via code (gameObject.AddComponent<IAPHelper>()), which
                    // is a fully supported usage pattern — it just means there is no prefab/scene asset to
                    // read its 'products' catalog from. Fall back to a temporary scratch instance to read
                    // whatever catalog the component would have at runtime if nothing overrides it in code.
                    var (defaultCatalog, instantiationError) = TryReadDefaultProductCatalog();

                    results.Add(new AuditResult
                    {
                        Category = "IAPHelper",
                        Title = "IAPHelper is added at runtime via AddComponent<IAPHelper>()",
                        Severity = AuditSeverity.Pass,
                        Detail = "Found in:\n" + string.Join("\n", runtimeAddComponentSites.Select(s => $"- {s}")) +
                                  (instantiationError == null
                                      ? $"\nCatalog read from a scratch instance of the compiled component (its default, unless overridden in code): {string.Join(", ", defaultCatalog)}"
                                      : $"\nCould not read the default catalog from a scratch instance: {instantiationError}"),
                        FixHint = explicitProductsOverrideSites.Count > 0
                            ? "This project also assigns/overrides '.products' in code (see below) — the audit cannot see the runtime value of that override, only the compiled default. Verify the overridden catalog manually."
                            : null
                    });

                    foreach (var id in defaultCatalog)
                        catalogIds.Add(id);
                }
                else
                {
                    results.Add(new AuditResult
                    {
                        Category = "IAPHelper",
                        Title = "No IAPHelper component found in the project",
                        Severity = AuditSeverity.Fail,
                        Detail = "No GameObject with the IAPHelper component was found in project prefabs or any currently-open scene.",
                        FixHint = "Add the IAPHelper component to your persistent Main or Bootstrap prefab (or the root GameObject in your initial scene). DontDestroyOnLoad is applied automatically — no code required."
                    });
                }
            }
            else if (helperInstances.Count > 1)
            {
                results.Add(new AuditResult
                {
                    Category = "IAPHelper",
                    Title = $"{helperInstances.Count} IAPHelper components found",
                    Severity = AuditSeverity.Warning,
                    Detail = "IAPHelper is a singleton (DontDestroyOnLoad); multiple instances across different prefabs/scenes is only safe if just one of them ever gets instantiated at runtime (the others self-destroy in Awake). Verify this is intentional.",
                    FixHint = string.Join("\n", helperInstances.Select(h => $"- {h.Location}"))
                });
            }
            else
            {
                results.Add(new AuditResult
                {
                    Category = "IAPHelper",
                    Title = "1 IAPHelper component found",
                    Severity = AuditSeverity.Pass,
                    Detail = helperInstances[0].Location
                });
            }

            if (helperInstances.Count > 0 && runtimeAddComponentSites.Count > 0)
            {
                // Real incident: a bootstrap did "if (GetComponent<IAPHelper>() == null) AddComponent<IAPHelper>()" during
                // its own Awake, before the prefab's IAPHelper was reachable. The added copy became the singleton and the
                // prefab's helper then removed itself (older versions destroyed the whole bootstrap GameObject).
                results.Add(new AuditResult
                {
                    Category = "IAPHelper",
                    Title = "IAPHelper is both serialized and added in code",
                    Severity = AuditSeverity.Warning,
                    Detail = "A prefab/scene already carries IAPHelper, and code also adds one:\n" +
                             string.Join("\n", runtimeAddComponentSites.Select(s => $"- {s}")) +
                             "\nTwo helpers start in the same frame; whichever Awakes first wins and the serialized catalog may be ignored.",
                    FixHint = "Remove the AddComponent<IAPHelper>() call and keep the component on the prefab (or the reverse, but not both)."
                });
            }

            foreach (var found in helperInstances)
            {
                var helper = found.Component;

                if (helper.products == null || helper.products.Count == 0)
                {
                    results.Add(new AuditResult
                    {
                        Category = "IAPHelper",
                        Title = "Empty product catalog",
                        Severity = AuditSeverity.Fail,
                        Detail = $"'{found.Location}' has no products configured in its 'products' list.",
                        FixHint = "Fill 'products' with at least one ProductConfig whose 'id' matches the store SKU."
                    });
                    continue;
                }

                foreach (var p in helper.products)
                {
                    if (!string.IsNullOrWhiteSpace(p.id))
                        catalogIds.Add(p.id);
                }

                var emptyIds = helper.products.Where(p => string.IsNullOrWhiteSpace(p.id)).ToList();
                if (emptyIds.Count > 0)
                {
                    results.Add(new AuditResult
                    {
                        Category = "IAPHelper",
                        Title = "Product with an empty id in the catalog",
                        Severity = AuditSeverity.Fail,
                        Detail = $"'{found.Location}' has {emptyIds.Count} entr(y/ies) in 'products' with no 'id' set.",
                        FixHint = "Every ProductConfig needs a non-empty 'id' (it's the identifier used in code, GetProduct, HasPurchased, etc.)."
                    });
                }

                var duplicateIds = helper.products
                    .Where(p => !string.IsNullOrWhiteSpace(p.id))
                    .GroupBy(p => p.id)
                    .Where(g => g.Count() > 1)
                    .Select(g => g.Key)
                    .ToList();
                if (duplicateIds.Count > 0)
                {
                    results.Add(new AuditResult
                    {
                        Category = "IAPHelper",
                        Title = "Duplicate product IDs in the catalog",
                        Severity = AuditSeverity.Warning,
                        Detail = $"'{found.Location}': {string.Join(", ", duplicateIds)}",
                        FixHint = "Remove the duplicate entries in 'products'."
                    });
                }

                if (helper.autoConfigurePlatformRestore)
                {
                    // Awake() overrides autoRestorePurchases per platform, so the serialized value is irrelevant.
                    results.Add(new AuditResult
                    {
                        Category = "IAPHelper",
                        Title = "autoRestorePurchases is configured per platform at runtime",
                        Severity = AuditSeverity.Pass,
                        Detail = $"autoConfigurePlatformRestore is on: true on Android/Amazon, false on iOS/macOS ('{found.Location}')."
                    });
                    continue;
                }

                results.Add(new AuditResult
                {
                    Category = "IAPHelper",
                    Title = $"autoRestorePurchases = {helper.autoRestorePurchases}",
                    Severity = AuditSeverity.Info,
                    Detail = "Recommended: true on Android/Amazon (silent restore), false on iOS/macOS (requires an explicit button per Apple's policy). " +
                              "If this value is fixed in the Inspector for a multi-platform build, prefer setting it at runtime via IAPHelper.RecommendedAutoRestoreForCurrentPlatform.",
                    FixHint = $"'{found.Location}'"
                });
            }

            return catalogIds;
        }

        private static void AuditFormAndButtonInstances(
            List<AuditResult> results,
            List<FoundComponent<BaseIAPForm>> formInstances,
            List<FoundComponent<UI.IAPProductButton>> buttonInstances)
        {
            int totalUiCount = formInstances.Count + buttonInstances.Count;
            if (totalUiCount == 0)
            {
                results.Add(new AuditResult
                {
                    Category = "Purchase UI",
                    Title = "No IAP purchase form or button found in the project",
                    Severity = AuditSeverity.Warning,
                    Detail = "No BaseIAPForm or IAPProductButton was found in prefabs/scenes. If the game purchases products without dedicated UI, ignore this warning.",
                    FixHint = "Add an IAPProductButton or BaseIAPForm component to your shop/purchase prefabs."
                });
                return;
            }

            foreach (var found in formInstances)
            {
                if (string.IsNullOrWhiteSpace(found.Component.productId))
                {
                    results.Add(new AuditResult
                    {
                        Category = "BaseIAPForm",
                        Title = "IAP form with no productId configured",
                        Severity = AuditSeverity.Fail,
                        Detail = found.Location,
                        FixHint = "Fill in the 'productId' field in the Inspector with the same id registered in IAPHelper.products."
                    });
                }
            }

            foreach (var found in buttonInstances)
            {
                if (string.IsNullOrWhiteSpace(found.Component.productId))
                {
                    results.Add(new AuditResult
                    {
                        Category = "IAPProductButton",
                        Title = "IAP product button with no productId configured",
                        Severity = AuditSeverity.Fail,
                        Detail = found.Location,
                        FixHint = "Fill in the 'productId' field in the Inspector matching an id in IAPHelper.products."
                    });
                }
            }
        }

        private static void AuditProductIdCrossReference(
            List<AuditResult> results,
            List<FoundComponent<BaseIAPForm>> formInstances,
            List<FoundComponent<UI.IAPProductButton>> buttonInstances,
            HashSet<string> catalogIds)
        {
            var referencedIds = new HashSet<string>();

            foreach (var found in formInstances)
            {
                var productId = found.Component.productId;
                if (string.IsNullOrWhiteSpace(productId))
                    continue;

                referencedIds.Add(productId);

                if (!catalogIds.Contains(productId))
                {
                    results.Add(new AuditResult
                    {
                        Category = "Product ID Consistency",
                        Title = $"Form references productId '{productId}' that isn't in any known IAPHelper catalog",
                        Severity = AuditSeverity.Fail,
                        Detail = found.Location,
                        FixHint = "Make the 'id' in IAPHelper.products and the form's 'productId' identical (case-sensitive)."
                    });
                }
            }

            foreach (var found in buttonInstances)
            {
                var productId = found.Component.productId;
                if (string.IsNullOrWhiteSpace(productId))
                    continue;

                referencedIds.Add(productId);

                if (!catalogIds.Contains(productId))
                {
                    results.Add(new AuditResult
                    {
                        Category = "Product ID Consistency",
                        Title = $"IAPProductButton references productId '{productId}' that isn't in any known IAPHelper catalog",
                        Severity = AuditSeverity.Fail,
                        Detail = found.Location,
                        FixHint = "Make the 'id' in IAPHelper.products and the button's 'productId' identical (case-sensitive)."
                    });
                }
            }

            if ((formInstances.Count > 0 || buttonInstances.Count > 0) && catalogIds.Count > 0)
            {
                var orphanCatalogIds = catalogIds.Except(referencedIds).ToList();
                if (orphanCatalogIds.Count > 0)
                {
                    results.Add(new AuditResult
                    {
                        Category = "Product ID Consistency",
                        Title = "Product(s) in catalog with no UI component referencing them",
                        Severity = AuditSeverity.Info,
                        Detail = string.Join(", ", orphanCatalogIds),
                        FixHint = "Confirm whether these products are intended to be purchased programmatically via IAPHelper.PurchaseAsync."
                    });
                }
            }
        }

        private static void AuditSourceWiring(
            List<AuditResult> results,
            List<string> csFiles,
            List<FoundComponent<IAPHelper>> helperInstances)
        {
            bool hasFallbackInCode = AnyFileMatches(csFiles, @"HasPurchasedFallback\s*=");
            bool hasConfiguredPlayerPrefsFallback = helperInstances.Any(h =>
                h.Component.products != null &&
                h.Component.products.Any(p => !string.IsNullOrEmpty(p.playerPrefsFallbackKey)));

            bool hasFallback = hasFallbackInCode || hasConfiguredPlayerPrefsFallback;

            results.Add(new AuditResult
            {
                Category = "Game Save Integration",
                Title = hasFallback ? "Product ownership fallback is configured" : "No ownership fallback was found in code or catalog",
                Severity = hasFallback ? AuditSeverity.Pass : AuditSeverity.Warning,
                Detail = hasFallback
                    ? (hasFallbackInCode ? "Found IAPHelper.HasPurchasedFallback in code." : "Found playerPrefsFallbackKey configured in IAPHelper products.")
                    : "Without this hook, IAPHelper.HasPurchased() can only answer based on the StoreController's cache — if the app opens offline, the local check can fail even though the game's save data already marks it as unlocked.",
                FixHint = hasFallback ? null : "Assign IAPHelper.HasPurchasedFallback in code, or configure playerPrefsFallbackKey on your non-consumable products."
            });

            bool hasEntitlementListener = AnyFileMatches(csFiles, @"OnEntitlementGranted\s*\+=");
            bool hasPurchasesFetchedListener = AnyFileMatches(csFiles, @"OnPurchasesFetched\s*\+=");
            bool hasUnityEventWiring = helperInstances.Any(h =>
                h.Component.products != null &&
                h.Component.products.Any(p => p.onEntitlementGranted != null && p.onEntitlementGranted.GetPersistentEventCount() > 0));

            bool isEntitlementHandled = hasEntitlementListener || hasUnityEventWiring;

            results.Add(new AuditResult
            {
                Category = "Game Save Integration",
                Title = isEntitlementHandled
                    ? (hasEntitlementListener ? "OnEntitlementGranted is being listened to in code" : "Products have onEntitlementGranted UnityEvents wired in Inspector")
                    : (hasPurchasesFetchedListener
                        ? "Only OnPurchasesFetched is being listened to (consider migrating to OnEntitlementGranted)"
                        : "No purchase-grant listener found"),
                Severity = isEntitlementHandled ? AuditSeverity.Pass : (hasPurchasesFetchedListener ? AuditSeverity.Warning : AuditSeverity.Fail),
                Detail = isEntitlementHandled
                    ? (hasEntitlementListener
                        ? "Found at least one subscription to IAPHelper.OnEntitlementGranted (covers live purchases + restore)."
                        : "Found persistent UnityEvent listeners wired on IAPHelper product entries.")
                    : "Without a grant listener, nothing in the game reacts when IAPHelper confirms a purchase or restore.",
                FixHint = isEntitlementHandled ? null : "Subscribe to IAPHelper.Instance.OnEntitlementGranted at boot, or wire methods into OnEntitlementGranted in the IAPHelper Inspector."
            });
        }

        private static void AuditErrorDialogWiring(
            List<AuditResult> results,
            List<string> csFiles,
            List<FoundComponent<BaseIAPForm>> formInstances)
        {
            // Only relevant when the game has purchase forms: BaseIAPForm.ShowError is what reports
            // "no previous purchase found", "purchase failed", "restore failed", etc. to the player.
            if (formInstances.Count == 0)
                return;

            bool isHooked = AnyFileMatches(csFiles, @"OnShowErrorNotification\s*(\+=|=(?!=))");

            results.Add(new AuditResult
            {
                Category = "Purchase UI",
                Title = isHooked
                    ? "Error dialog is wired (BaseIAPForm.OnShowErrorNotification)"
                    : "No error dialog popup is wired for IAP errors",
                Severity = isHooked ? AuditSeverity.Pass : AuditSeverity.Warning,
                Detail = isHooked
                    ? "Found an assignment to BaseIAPForm.OnShowErrorNotification in code."
                    : "Without this hook, BaseIAPForm only writes IAP errors to the console (Debug.LogError). The player sees nothing when Restore finds no previous purchase, a purchase fails, or the store is not ready.",
                FixHint = isHooked
                    ? null
                    : "At boot, assign BaseIAPForm.OnShowErrorNotification = msg => <your error dialog>.ShowError(msg); (or override ShowError in your BaseIAPForm subclass)."
            });
        }

        private static readonly Regex FormSubclassRegex = new Regex(
            @"class\s+(?<name>\w+)\s*:\s*(?:[\w.]*\.)?BaseIAPForm\b",
            RegexOptions.Compiled);

        private static readonly Regex OnRestoreSuccessOverrideRegex = new Regex(
            @"override\s+void\s+OnRestoreSuccess\s*\(",
            RegexOptions.Compiled);

        private static void AuditRestoreFlow(
            List<AuditResult> results,
            List<string> csFiles,
            List<string> ownedFiles,
            List<FoundComponent<BaseIAPForm>> formInstances,
            List<FoundComponent<UI.IAPRestoreButton>> restoreButtons)
        {
            bool hasFormRestoreButton = formInstances.Any(f => f.Component.btRestorePurchases != null);
            bool hasRestoreButtonComponent = restoreButtons.Count > 0;
            bool hasCustomWiring = HasProjectAssetWithText("m_MethodName: RestorePurchases")
                                   || AnyFileMatches(csFiles, @"\.RestorePurchases\s*\(");

            bool hasRestoreEntry = hasFormRestoreButton || hasRestoreButtonComponent || hasCustomWiring;

            results.Add(new AuditResult
            {
                Category = "Restore Purchases",
                Title = hasRestoreEntry
                    ? "A Restore Purchases entry point exists"
                    : "No Restore Purchases button is wired",
                Severity = hasRestoreEntry ? AuditSeverity.Pass : AuditSeverity.Warning,
                Detail = hasRestoreEntry
                    ? (hasRestoreButtonComponent ? "Found IAPRestoreButton in the project."
                        : hasFormRestoreButton ? "Found BaseIAPForm.btRestorePurchases assigned."
                        : "Found a button/UnityEvent or code calling RestorePurchases.")
                    : "Apple App Store Review Guideline 3.1.1 requires a visible Restore Purchases control on iOS/macOS, and nothing in this project's prefabs, scenes or code triggers a restore.",
                FixHint = hasRestoreEntry
                    ? null
                    : "Add an IAPRestoreButton to your Options/Shop screen, or assign BaseIAPForm.btRestorePurchases, or wire a button's OnClick to RestorePurchases."
            });

            // A BaseIAPForm restore only calls GrantPurchasedContent + OnProductAlreadyOwned by default,
            // so a subclass that never overrides OnRestoreSuccess leaves its dialog open after a restore.
            foreach (var file in ownedFiles)
            {
                string content;
                try
                {
                    content = File.ReadAllText(file);
                }
                catch
                {
                    continue;
                }

                var match = FormSubclassRegex.Match(content);
                if (!match.Success)
                    continue;

                bool overridesRestoreSuccess = OnRestoreSuccessOverrideRegex.IsMatch(content);
                var location = ToProjectRelativePath(file);

                results.Add(new AuditResult
                {
                    Category = "Restore Purchases",
                    Title = overridesRestoreSuccess
                        ? $"{match.Groups["name"].Value} handles OnRestoreSuccess"
                        : $"{match.Groups["name"].Value} does not override OnRestoreSuccess",
                    Severity = overridesRestoreSuccess ? AuditSeverity.Pass : AuditSeverity.Warning,
                    Detail = overridesRestoreSuccess
                        ? location
                        : $"{location}: after a successful Restore the form stays open and shows no result to the player, because only a live purchase calls OnPurchaseSuccess.",
                    FixHint = overridesRestoreSuccess
                        ? null
                        : $"In {match.Groups["name"].Value}, override OnRestoreSuccess() to close the dialog / refresh the UI (e.g. the same thing OnPurchaseSuccess does)."
                });
            }
        }

        /// <summary>
        /// True if any prefab or scene under Assets/ contains the given text. Used to detect UnityEvent
        /// wiring (e.g. a button's OnClick pointing at RestorePurchases), which is not visible in C# source.
        /// </summary>
        private static bool HasProjectAssetWithText(string text)
        {
            foreach (var guid in AssetDatabase.FindAssets("t:Prefab t:Scene"))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!IsProjectAssetPath(path))
                    continue;

                try
                {
                    if (File.ReadAllText(path).Contains(text))
                        return true;
                }
                catch
                {
                    // Unreadable asset: treat as "not found" rather than failing the whole audit.
                }
            }
            return false;
        }

        /// <summary>
        /// Unity's Codeless IAP (IAPButton, IAPListener, CodelessIAPStoreListener) next to IAPHelper: its
        /// auto-initialization opens a second store connection, and its API is obsolete in IAP v5.
        /// </summary>
        private static void AuditLegacyCodeless(List<AuditResult> results, List<string> csFiles)
        {
            const string category = "Legacy Codeless IAP";
            var scripts = IAPLegacyCodelessCheck.FindCodelessScripts(csFiles);
            var assets = IAPLegacyCodelessCheck.FindCodelessComponentAssets();
            var autoInit = IAPLegacyCodelessCheck.IsAutoInitEnabled();

            if (autoInit)
            {
                results.Add(new AuditResult
                {
                    Category = category,
                    Title = "Codeless IAP auto-initializes next to IAPHelper",
                    Severity = AuditSeverity.Fail,
                    Detail = $"{IAPLegacyCodelessCheck.CatalogPath} has enableCodelessAutoInitialization = true, so Unity opens its own " +
                             "store connection at startup in addition to IAPHelper's. Purchases and restores can be processed twice or by the wrong listener.",
                    FixHint = scripts.Count + assets.Count == 0
                        ? "Tools > Wagenheimer > IAP Helper > Disable Codeless Auto-Initialization (also done automatically on the next editor start)."
                        : "Move the Codeless code and components listed here to IAPHelper, then Tools > Wagenheimer > IAP Helper > Disable Codeless Auto-Initialization."
                });
            }

            if (scripts.Count > 0)
            {
                results.Add(new AuditResult
                {
                    Category = category,
                    Title = $"{scripts.Count} script(s) still use the obsolete Codeless API",
                    Severity = AuditSeverity.Warning,
                    Detail = "IAPButton / IAPListener / CodelessIAPStoreListener are obsolete in IAP v5 (CS0618) and bypass IAPHelper:\n" +
                             string.Join("\n", scripts.Select(s => "  " + s)),
                    FixHint = "Replace them with IAPHelper: IAPHelper.Instance.PurchaseAsync(id, onGranted) to buy, GetPrice(id) / OnProductsFetched " +
                              "for prices, RestorePurchases(...) to restore; on prefabs use IAPProductButton / IAPRestoreButton."
                });
            }

            if (assets.Count > 0)
            {
                results.Add(new AuditResult
                {
                    Category = category,
                    Title = $"{assets.Count} prefab(s)/scene(s) still have an IAPButton or IAPListener component",
                    Severity = AuditSeverity.Warning,
                    Detail = string.Join("\n", assets.Select(a => "  " + a)),
                    FixHint = "Replace each IAPButton with an IAPProductButton (same productId) and remove IAPListener; wire purchase events to IAPHelper."
                });
            }

            if (!autoInit && scripts.Count == 0 && assets.Count == 0)
            {
                results.Add(new AuditResult
                {
                    Category = category,
                    Title = "No Codeless IAP left in the project",
                    Severity = AuditSeverity.Pass,
                    Detail = "IAPHelper is the only store connection."
                });
            }
        }

        private static void AuditPackageVersion(List<AuditResult> results)
        {
            var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(IAPHelperAudit).Assembly);
            var version = packageInfo?.version ?? "unknown";

            var minFixedVersion = new Version(1, 1, 0);
            var isFixedVersion = Version.TryParse(version, out var parsed) && parsed >= minFixedVersion;

            results.Add(new AuditResult
            {
                Category = "Package Version",
                Title = $"com.wagenheimer.iaphelper {version}",
                Severity = isFixedVersion ? AuditSeverity.Pass : AuditSeverity.Warning,
                Detail = isFixedVersion
                    ? "Includes persistent purchase grant/confirmation (not tied to the purchase UI/timeout) and automatic re-fetch on app resume."
                    : "Versions before 1.1.0 only grant/confirm a purchase through a temporary listener created in PurchaseAsync, which unsubscribes after 60s or when the form closes. " +
                      "If the store's confirmation arrives later than that (app minimized during checkout, pending/deferred payment, etc.), the purchase stays stuck as Pending forever.",
                FixHint = isFixedVersion ? null : "Tools > Wagenheimer > IAP Helper > Check for Updates..."
            });
        }

        #endregion

        #region Project Scanning

        private struct FoundComponent<T> where T : Component
        {
            public T Component;
            public string Location;
        }

        private static List<FoundComponent<T>> FindAllComponents<T>() where T : Component
        {
            var found = new List<FoundComponent<T>>();

            // Prefabs: components can be read directly off the asset, without opening any scene.
            // AssetDatabase.FindAssets already excludes read-only package content unless explicitly asked
            // for, but we scope to "Assets/" defensively too since embedded/local packages can still surface here.
            foreach (var guid in AssetDatabase.FindAssets("t:Prefab"))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!IsProjectAssetPath(path))
                    continue;

                var go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (go == null) continue;

                foreach (var component in go.GetComponentsInChildren<T>(true))
                {
                    found.Add(new FoundComponent<T>
                    {
                        Component = component,
                        Location = $"Prefab: {path} ({component.gameObject.name})"
                    });
                }
            }

            // Scenes: only scan the scenes that are already open in the editor.
            // Opening ALL scenes via EditorSceneManager.OpenScene on large projects causes an
            // editor freeze. Full multi-scene scanning should only be done as an explicit opt-in
            // action (e.g. a separate "Deep Scan All Scenes" button), not on every audit run.
            for (int si = 0; si < UnityEngine.SceneManagement.SceneManager.sceneCount; si++)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(si);
                if (!scene.isLoaded || !IsProjectAssetPath(scene.path))
                    continue;

                foreach (var root in scene.GetRootGameObjects())
                {
                    foreach (var component in root.GetComponentsInChildren<T>(true))
                    {
                        // An instance of a project prefab is the same component already found in the
                        // prefab scan above: counting it again reports a duplicate that does not exist.
                        var source = PrefabUtility.GetCorrespondingObjectFromOriginalSource(component);
                        if (source != null && IsProjectAssetPath(AssetDatabase.GetAssetPath(source)))
                            continue;

                        found.Add(new FoundComponent<T>
                        {
                            Component = component,
                            Location = $"Scene: {scene.path} ({component.gameObject.name})"
                        });
                    }
                }
            }

            return found;
        }

        /// <summary>
        /// True for assets that live in the project's own "Assets/" folder — excludes read-only package
        /// content resolved under "Packages/" or "Library/PackageCache/", which cannot be opened/modified
        /// and isn't what this audit is trying to verify anyway (we audit the CONSUMING project's setup).
        /// </summary>
        private static bool IsProjectAssetPath(string assetPath)
        {
            return !string.IsNullOrEmpty(assetPath) && assetPath.Replace('\\', '/').StartsWith("Assets/", StringComparison.OrdinalIgnoreCase);
        }

        private static IEnumerable<string> FindAllSceneAssetPathsNotInBuildSettings()
        {
            var inBuild = new HashSet<string>(EditorBuildSettings.scenes.Select(s => s.path));
            foreach (var guid in AssetDatabase.FindAssets("t:Scene"))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!inBuild.Contains(path))
                    yield return path;
            }
        }

        /// <summary>
        /// Instantiates a throwaway, hidden IAPHelper to read its compiled default 'products' catalog when
        /// no prefab/scene instance exists to inspect. Created and destroyed within a single edit-mode call;
        /// never enters play mode and is never saved.
        /// </summary>
        private static (List<string> ids, string error) TryReadDefaultProductCatalog()
        {
            GameObject go = null;
            try
            {
                go = new GameObject("~IAPHelperAudit_Scratch") { hideFlags = HideFlags.HideAndDontSave };
                // Deactivate BEFORE adding the component: Unity defers Awake()/OnEnable() until a component's
                // GameObject first becomes active, so this prevents IAPHelper.Awake() from running at all
                // (it calls DontDestroyOnLoad, which is invalid outside Play Mode, and would overwrite the
                // real IAPHelper.Instance singleton if this audit is ever run while the game is playing).
                go.SetActive(false);
                var helper = go.AddComponent<IAPHelper>();
                var ids = (helper.products ?? new List<ProductConfig>())
                    .Where(p => !string.IsNullOrWhiteSpace(p.id))
                    .Select(p => p.id)
                    .ToList();
                return (ids, null);
            }
            catch (Exception ex)
            {
                return (new List<string>(), ex.Message);
            }
            finally
            {
                if (go != null)
                    UnityEngine.Object.DestroyImmediate(go);
            }
        }

        private static readonly Regex AddComponentIAPHelperRegex = new Regex(
            @"AddComponent\s*(<\s*IAPHelper\s*>|\(\s*typeof\s*\(\s*IAPHelper\s*\)\s*\))",
            RegexOptions.Compiled);

        private static readonly Regex ProductsOverrideRegex = new Regex(
            @"\.\s*products\s*=(?!=)",
            RegexOptions.Compiled);

        private static List<string> FindRuntimeAddComponentSites(List<string> csFiles)
        {
            return FindMatchingLines(csFiles, AddComponentIAPHelperRegex);
        }

        private static List<string> FindProductsOverrideSites(List<string> csFiles)
        {
            return FindMatchingLines(csFiles, ProductsOverrideRegex);
        }

        private static List<string> FindMatchingLines(List<string> files, Regex regex)
        {
            var hits = new List<string>();
            foreach (var file in files)
            {
                string[] lines;
                try
                {
                    lines = File.ReadAllLines(file);
                }
                catch
                {
                    continue;
                }

                for (int i = 0; i < lines.Length; i++)
                {
                    if (IsCommentLine(lines[i])) continue; // a removed AddComponent left as a comment is not a call site
                    if (regex.IsMatch(lines[i]))
                        hits.Add($"{ToProjectRelativePath(file)}:{i + 1}");
                }
            }
            return hits;
        }

        private static string ToProjectRelativePath(string absolutePath)
        {
            var dataPath = Application.dataPath.Replace('\\', '/');
            var normalized = absolutePath.Replace('\\', '/');
            if (normalized.StartsWith(dataPath, StringComparison.OrdinalIgnoreCase))
                return "Assets" + normalized.Substring(dataPath.Length);
            return normalized;
        }

        internal static bool IsCommentLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return false;
            string trimmed = line.TrimStart();
            return trimmed.StartsWith("//", StringComparison.Ordinal) ||
                   trimmed.StartsWith("*", StringComparison.Ordinal) ||
                   trimmed.StartsWith("/*", StringComparison.Ordinal);
        }

        private static List<string> SafeGetAllScripts()
        {
            try
            {
                return Directory.GetFiles(Application.dataPath, "*.cs", SearchOption.AllDirectories).ToList();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[IAPHelperAudit] Failed to scan .cs files: {ex.Message}");
                return new List<string>();
            }
        }

        private static bool AnyFileMatches(List<string> files, string pattern)
        {
            var regex = new Regex(pattern, RegexOptions.Compiled);
            foreach (var file in files)
            {
                string content;
                try
                {
                    content = File.ReadAllText(file);
                }
                catch
                {
                    continue;
                }

                if (regex.IsMatch(content))
                    return true;
            }
            return false;
        }

        #endregion

        #region Report Formatting

        public static string ToMarkdown(List<AuditResult> results)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# IAP Helper - Audit Report");
            sb.AppendLine();
            sb.AppendLine($"Generated at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine();

            var fails = results.Count(r => r.Severity == AuditSeverity.Fail);
            var warnings = results.Count(r => r.Severity == AuditSeverity.Warning);
            sb.AppendLine($"**Summary:** {fails} failure(s), {warnings} warning(s), {results.Count} check(s) total.");
            sb.AppendLine();

            foreach (var group in results.GroupBy(r => r.Category))
            {
                sb.AppendLine($"## {group.Key}");
                foreach (var r in group)
                {
                    var icon = r.Severity switch
                    {
                        AuditSeverity.Pass => "✅",
                        AuditSeverity.Info => "ℹ️",
                        AuditSeverity.Warning => "⚠️",
                        AuditSeverity.Fail => "❌",
                        _ => "-"
                    };
                    sb.AppendLine($"- {icon} **{r.Title}**");
                    if (!string.IsNullOrEmpty(r.Detail))
                        sb.AppendLine($"  - {r.Detail}");
                    if (!string.IsNullOrEmpty(r.FixHint))
                        sb.AppendLine($"  - _How to fix:_ {r.FixHint}");
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }

        private static string ProjectLabel()
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(IAPHelperAudit).Assembly);
            return $"Unity {Application.unityVersion}, " +
                   $"{package?.name ?? "com.wagenheimer.iaphelper"} {package?.version ?? "unknown"}, " +
                   $"active build target {EditorUserBuildSettings.activeBuildTarget}";
        }

        /// <summary>
        /// Turns a single finding into a ready-to-paste task for an AI coding agent. The prompt
        /// carries the reason (evidence) and the expected fix, and asks the agent to explain the
        /// cause and apply the safest automatic correction, then re-run the audit to confirm.
        /// </summary>
        public static string BuildPrompt(AuditResult r)
        {
            var severityAction = r.Severity switch
            {
                AuditSeverity.Fail =>
                    "This is a blocking error: it makes purchases, restores or ownership checks fail. It must be fixed.",
                AuditSeverity.Warning =>
                    "This is a risk: depending on the platform or flow it can fail silently (e.g. a purchase that never grants). Verify whether it applies and fix it if it does.",
                _ =>
                    "This is informational: confirm whether the current value is correct for the target platforms and adjust it if it is not."
            };

            var sb = new StringBuilder();
            sb.AppendLine("Context: " + ProjectLabel() + ".");
            sb.AppendLine("A Unity IAP Helper setup audit (Tools > Wagenheimer > IAP Helper > Dashboard > Setup Audit) reported the finding below.");
            sb.AppendLine();
            sb.AppendLine($"Finding: {r.Category} - {r.Title}");
            sb.AppendLine($"Severity: {r.Severity}");
            if (!string.IsNullOrEmpty(r.Detail))
                sb.AppendLine("Evidence: " + r.Detail);
            if (!string.IsNullOrEmpty(r.FixHint))
                sb.AppendLine("Suggested fix: " + r.FixHint);
            sb.AppendLine();
            sb.AppendLine(severityAction);
            sb.AppendLine();
            sb.AppendLine("Task:");
            sb.AppendLine("1. Explain, in a few lines, why this happens and the concrete impact for this project.");
            sb.AppendLine("2. Inspect the relevant prefabs/scenes/scripts referenced in the evidence.");
            sb.AppendLine("3. Apply the safest, most correct automatic fix, following the project's existing conventions and the IAP Helper's intended usage. For a multiplatform build prefer runtime wiring (e.g. IAPHelper.RecommendedAutoRestoreForCurrentPlatform) over a hardcoded per-platform Inspector value.");
            sb.AppendLine("4. Keep the change minimal: do not refactor unrelated code and do not break the IAPHelper singleton / DontDestroyOnLoad behaviour.");
            sb.AppendLine("5. Re-run the audit (Tools > Wagenheimer > IAP Helper > Dashboard > Setup Audit) and confirm the finding is now Pass - or, if the current setup is intentional, explain why it should stay.");
            sb.AppendLine();
            sb.AppendLine("Implement the fix directly unless a change is destructive; do not ask for confirmation first.");
            return sb.ToString();
        }

        /// <summary>
        /// Combined prompt covering every actionable finding at once, so an AI agent can work
        /// through all warnings/errors in a single pass. Returns a short notice when nothing is pending.
        /// </summary>
        public static string ToPromptMarkdown(List<AuditResult> results)
        {
            var pending = results.Where(r => !string.IsNullOrEmpty(r.Prompt)).ToList();
            if (pending.Count == 0)
                return "No IAP Helper audit findings need attention.";

            var sb = new StringBuilder();
            sb.AppendLine("Context: " + ProjectLabel() + ".");
            sb.AppendLine("The IAP Helper setup audit reported the findings below. Work through them one at a time, keep each change minimal, and re-run Tools > Wagenheimer > IAP Helper > Dashboard > Setup Audit after each fix.");
            sb.AppendLine();

            for (int i = 0; i < pending.Count; i++)
            {
                var r = pending[i];
                sb.AppendLine($"{i + 1}. [{r.Severity}] {r.Category} - {r.Title}");
                if (!string.IsNullOrEmpty(r.Detail))
                    sb.AppendLine("   evidence: " + r.Detail.Replace("\n", " "));
                if (!string.IsNullOrEmpty(r.FixHint))
                    sb.AppendLine("   suggested fix: " + r.FixHint.Replace("\n", " "));
            }

            sb.AppendLine();
            sb.AppendLine("For each finding: explain the root cause and the concrete impact, inspect the referenced assets/scripts, then apply the safest, most correct automatic fix following the project's conventions. Prefer runtime wiring (e.g. IAPHelper.RecommendedAutoRestoreForCurrentPlatform) over hardcoded per-platform Inspector values for a multiplatform build. Do not break the IAPHelper singleton / DontDestroyOnLoad behaviour and do not refactor unrelated code. Implement the fixes directly unless a change is destructive.");
            return sb.ToString();
        }

        #endregion
    }

    /// <summary>
    /// Reflection-only wrapper over I2 Localization used to audit (and create) the translation terms
    /// <see cref="BaseIAPForm"/> looks up at runtime. Never references I2 directly, so the package still
    /// compiles when I2 isn't installed; every member degrades to "not available" instead of throwing.
    /// </summary>
    internal static class IAPLocalization
    {
        public const string DefaultLanguage = "English";

        /// <summary>Every term key IAPHelper passes to <c>BaseIAPForm.Translate</c>/its error mapping, with an English seed.</summary>
        public static readonly (string Key, string English)[] Terms =
        {
            ("error", "Error"),
            ("iapnotready", "Purchase system is not ready. Please wait..."),
            ("loading", "Loading..."),
            ("productnotfound", "Product not found."),
            ("purchased", "Already purchased"),
            ("purchasecompleted", "Purchase completed!"),
            ("purchasefailed", "Purchase failed."),
            ("purchaserestored", "Purchases restored!"),
            ("nopreviouspurchasefound", "No previous purchase found."),
            ("restorefailed", "Failed to restore purchases."),
            ("purchasingunavailable", "Purchasing is unavailable."),
            ("purchasepending", "A purchase is already pending."),
            ("productunavailable", "This product is unavailable."),
            ("signatureinvalid", "Purchase receipt validation failed."),
            ("purchasecancelled", "Purchase cancelled."),
            ("paymentdeclined", "Payment was declined."),
            ("duplicatetransaction", "This item has already been purchased."),
            ("alreadyownedmsg", "You already own this purchase, so no new charge was made. Your content has been restored."),
        };

        private static Type _locManager, _sourceType, _termDataType;
        private static MethodInfo _updateSources, _getTermData, _addTerm, _getLanguageIndex, _addLanguage, _setTranslation, _editorSetDirty;
        private static FieldInfo _sourcesField, _termLanguages;
        private static bool _resolved;

        public static bool IsAvailable
        {
            get
            {
                Resolve();
                return _sourceType != null && _getTermData != null && _sourcesField != null && _termLanguages != null;
            }
        }

        private static Type FindType(string fullName) =>
            AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(fullName)).FirstOrDefault(t => t != null);

        private static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;

            _locManager = FindType("I2.Loc.LocalizationManager");
            _sourceType = FindType("I2.Loc.LanguageSourceData");
            _termDataType = FindType("I2.Loc.TermData");
            if (_locManager == null || _sourceType == null || _termDataType == null) return;

            _updateSources = _locManager.GetMethod("UpdateSources", BindingFlags.Public | BindingFlags.Static);
            _sourcesField = _locManager.GetField("Sources", BindingFlags.Public | BindingFlags.Static);
            _getTermData = _sourceType.GetMethod("GetTermData", new[] { typeof(string), typeof(bool) });
            _addTerm = _sourceType.GetMethod("AddTerm", new[] { typeof(string) });
            _getLanguageIndex = _sourceType.GetMethod("GetLanguageIndex", new[] { typeof(string), typeof(bool), typeof(bool) });
            _addLanguage = _sourceType.GetMethod("AddLanguage", new[] { typeof(string) });
            _editorSetDirty = _sourceType.GetMethod("Editor_SetDirty", BindingFlags.Public | BindingFlags.Instance);
            _setTranslation = _termDataType.GetMethod("SetTranslation", new[] { typeof(int), typeof(string), typeof(string) });
            _termLanguages = _termDataType.GetField("Languages", BindingFlags.Public | BindingFlags.Instance);
        }

        private static IList Sources()
        {
            if (!IsAvailable) return null;
            _updateSources?.Invoke(null, null);
            return _sourcesField.GetValue(null) as IList;
        }

        public static bool TermExists(string term)
        {
            if (string.IsNullOrEmpty(term)) return false;
            var sources = Sources();
            if (sources == null) return false;
            foreach (var s in sources)
                if (_getTermData.Invoke(s, new object[] { term, false }) != null) return true;
            return false;
        }

        /// <summary>
        /// Every language's text for <paramref name="term"/> in the first I2 source that has it (empty when the term
        /// or I2 is missing). Used by the component inspectors to preview what a localized field will show.
        /// </summary>
        public static List<(string Language, string Text)> GetTranslations(string term)
        {
            var result = new List<(string, string)>();
            if (string.IsNullOrEmpty(term)) return result;

            var sources = Sources();
            if (sources == null) return result;

            foreach (var source in sources)
            {
                var termData = _getTermData.Invoke(source, new object[] { term, false });
                if (termData == null) continue;

                var texts = _termLanguages.GetValue(termData) as string[] ?? Array.Empty<string>();
                var languages = source.GetType().GetField("mLanguages", BindingFlags.Public | BindingFlags.Instance)?.GetValue(source) as IList;
                for (int i = 0; i < texts.Length; i++)
                {
                    var language = languages != null && i < languages.Count ? LanguageName(languages[i]) : $"#{i}";
                    result.Add((language, texts[i]));
                }

                break;
            }

            return result;
        }

        /// <summary>I2's current language (what the game shows right now), or null.</summary>
        public static string CurrentLanguage
        {
            get
            {
                Resolve();
                try
                {
                    return _locManager?.GetProperty("CurrentLanguage", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as string;
                }
                catch
                {
                    return null;
                }
            }
        }

        private static string LanguageName(object languageData) =>
            languageData?.GetType().GetField("Name", BindingFlags.Public | BindingFlags.Instance)?.GetValue(languageData) as string ?? "?";

        /// <summary>The IAPHelper terms that do not exist in the project's I2 source (empty when I2 isn't installed).</summary>
        public static List<string> MissingKeys()
        {
            var missing = new List<string>();
            if (!IsAvailable) return missing;
            foreach (var t in Terms)
                if (!TermExists(t.Key)) missing.Add(t.Key);
            return missing;
        }

        /// <summary>
        /// Creates every missing IAPHelper term in the project's first I2 source, seeded with its English
        /// text (existing terms/translations are never touched), then saves. Returns the created keys.
        /// </summary>
        public static List<string> CreateMissingTerms()
        {
            var created = new List<string>();
            var sources = Sources();
            if (sources == null || sources.Count == 0 || _addTerm == null || _setTranslation == null) return created;

            foreach (var t in Terms)
            {
                if (TermExists(t.Key)) continue;

                var termData = _addTerm.Invoke(sources[0], new object[] { t.Key });
                if (termData == null) continue;

                var langIdx = (int)_getLanguageIndex.Invoke(sources[0], new object[] { DefaultLanguage, true, true });
                if (langIdx < 0)
                {
                    _addLanguage?.Invoke(sources[0], new object[] { DefaultLanguage });
                    langIdx = (int)_getLanguageIndex.Invoke(sources[0], new object[] { DefaultLanguage, true, true });
                    if (langIdx < 0) continue;
                }

                var languages = _termLanguages.GetValue(termData) as string[];
                if (languages == null || langIdx >= languages.Length || string.IsNullOrEmpty(languages[langIdx]))
                    _setTranslation.Invoke(termData, new object[] { langIdx, t.English ?? string.Empty, null });

                created.Add(t.Key);
            }

            if (created.Count > 0) SaveSources();
            return created;
        }

        public static void SaveSources()
        {
            var sources = Sources();
            if (sources == null) return;
            foreach (var s in sources) _editorSetDirty?.Invoke(s, null);
            AssetDatabase.SaveAssets();
        }
    }
}
