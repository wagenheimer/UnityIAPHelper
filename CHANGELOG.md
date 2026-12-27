# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.23.5] - 2026-12-27

### Fixed
- log a payment refused by the store as a warning, not an error (#2)

## [1.23.4] - 2026-12-22

### Fixed
- join in-flight purchases and downgrade store-unavailable logs to warnings

## [1.23.3] - 2026-12-22

### Fixed
- reconnect and retry a purchase refused because Google Play had disconnected

## [1.23.2] - 2026-12-13

### Changed
- docs: point Buy Me a Coffee link to profile

## [1.23.1] - 2026-12-12

### Changed
- docs: add Buy Me a Coffee link

## [1.23.0] - 2026-12-11

### Added
- show the debug overlay through the shared Debug Kit

## [1.22.4] - 2026-12-11

### Fixed
- debug overlay swallowed taps while rebuilding and threw with the new Input System only

## [1.22.3] - 2026-12-10

### Fixed
- give up on an unanswered store request so purchases can start again

## [1.22.2] - 2026-12-08

### Fixed
- a consumable can be bought again and is granted once per order

## [1.22.1] - 2026-12-07

### Fixed
- a purchase rejected because the store is not ready logs a warning

## [1.22.0] - 2026-12-05

### Added
- hide this debug overlay with the shared Wagenheimer switch

## [1.21.0] - 2026-12-01

### Added
- duplicate IAPHelper removes only itself and the audit flags serialized+AddComponent helpers

## [1.20.0] - 2026-11-30

### Added
- localize ownedText via I2 and rebuild the product/restore button inspectors

## [1.19.0] - 2026-11-30

### Added
- flag Inspector event calls that point at missing methods

## [1.18.0] - 2026-11-30

### Added
- detect legacy Codeless IAP and turn off its auto-initialization

## [1.17.2] - 2026-11-28

### Changed
- chore: re-slot menu under Tools/Wagenheimer

## [1.17.1] - 2026-11-15

### Fixed
- forward Initialize() from a duplicate helper to the live instance and tag logs with the helper id

## [1.17.0] - 2026-11-15

### Added
- PurchaseWhenReady, OnPurchaseCancelled and product id fallback for cancelled orders

## [1.16.2] - 2026-11-12

### Changed
- chore: commit the Unity-generated importer settings for IAPHelperCommon.uss

## [1.16.1] - 2026-11-12

### Changed
- chore: ignore Git Bash crash dumps (*.stackdump)

## [1.16.0] - 2026-11-12

### Added
- declare scripting defines for the Build Pipeline 2.0 registry
- add IAPBootstrap and FreemiumGate for free-then-unlock games

## [1.15.4] - 2026-11-09

### Fixed
- report store/catalog unavailability as warnings, not errors (STORM-TALE-2-A, STORM-TALE-2-D)

## [1.15.3] - 2026-11-05

### Fixed
- treat localized store cancellations as no-ops (STORM-TALE-2-K, STORM-TALE-2-M)

## [1.15.2] - 2026-11-05

### Fixed
- dedupe pending order confirmation and treat duplicate-order failures as owned (STORM-TALE-2-T, STORM-TALE-2-7)

## [Unreleased]

### Changed
- menu: the package's items now sit on a fixed alphabetical slot under **Tools ▸ Wagenheimer** (Package Hub first, Check for Updates last); internal order unchanged

### Added
- `IAPBootstrap.Ensure(productIds, prefabResourcePath)`: creates and initializes the shared `IAPHelper`
  from code (serialized Resources prefab first, programmatic non-consumable catalog as fallback), for
  games that keep product ids in constants instead of wiring a scene object. Also covers store-only
  builds without any ad SDK (for example a Mac App Store free build).
- `FreemiumGate`: "free up to N, then unlock" rule (`IsPaywalled(index)`, `IsUnlocked`, `RemainingFree`).
  Ownership comes from the store, `HasPurchasedFallback` (game save) or an optional callback, so it works
  offline. Plain C#, no scene object.

## [1.15.1] - 2026-11-01

### Fixed
- treat a cancelled restore as a no-op instead of an error

### Changed
- chore: add issue and pull request templates [skip ci]
- ci: add automated version bump workflow [skip ci]
- chore: add issue/PR templates and ecosystem footer [skip ci]
- docs: update install pin and version badge to the current release

## [1.15.0] - 2026-10-25

### Added
- `OnPurchaseUnavailable(productId, reason)` and `IsStoreReady`: a purchase attempted before the
  store connects or the catalog loads now reports immediately (also through
  `globalEvents.onPurchaseFailed` and as a failed `PurchaseResult` from `PurchaseAsync`) instead of
  leaving the UI waiting.
- Declared the `com.unity.services.core` dependency used by the assembly/initialization.

### Fixed
- `amazonId` no longer defaults to the game-specific `unlockfullgameamazon`; leave it empty to use the
  main product id and set it only when the Amazon SKU actually differs.
- Unity 6: the debug overlay lookup uses `FindAnyObjectByType` (no obsolete warning).

## [1.14.7] - 2026-10-25

### Fixed
- **"Disconnected from the store: GooglePlayStore connection failed" was reported as an error on transient store failures.** A dropped/unavailable store connection (Play Store updating, device offline, billing client unavailable) is now retried with exponential backoff (`storeConnectMaxRetries`, default 2, and `storeConnectRetryDelaySeconds`, default 5 s) before `onConnectionFailed` fires and before the failure is logged as an error. The same retry covers an exception thrown while connecting.
- The reconnect budget resets only when the catalog is actually fetched (a healthy connection), so a store that connects and immediately drops cannot loop forever; a user-facing attempt (`EnsureInitializedAsync`, i.e. opening the purchase form) starts a fresh budget.

## [1.14.6] - 2026-10-24

### Fixed
- **"FetchProducts cannot be invoked if a fetch is already in progress".** `FetchProducts` now coalesces requests: when the auth account changes (Google Play Games sign-in / cloud-save link) during the initial catalog fetch, the second request waits for the first instead of making Unity IAP throw. The pending request runs as soon as the in-flight one finishes.
- **Store handlers attached twice after a failed connect/fetch.** `Initialize()` could run again (a form retry or `EnsureInitializedAsync`) and registered every store event a second time, so each `OnStoreConnected` triggered two `FetchProducts` calls. Registration is now idempotent, the existing `StoreController` is reused, and an already-connected store only re-fetches the catalog instead of reconnecting.
- **A cancelled purchase showed "Purchase Failed!".** iOS reports a dismissed payment sheet as `Unknown` + "Request Cancelled". It is now detected as a cancellation (no error popup, no error log, `onPurchaseCancelled` fires) and `PurchaseAsync` normalizes `FailureReason` to `UserCancelled`.
- **"No previous purchase found" was reported as an error.** A restore that legitimately finds nothing now goes through `BaseIAPForm.ShowInfo` (same popup, informational log), so it no longer reaches crash reporting as an error.

### Added
- Product-catalog retry with exponential backoff (`productFetchMaxRetries`, default 3, and `productFetchRetryDelaySeconds`, default 3 s) before the failure is reported to the game, so a flaky store connection no longer leaves the purchase form permanently "not ready".

## [1.14.5] - 2026-10-12

### Fixed
- **"Store override reverse-lookup failed ... Unity Services not initialised" on every restored purchase.** IAP v5 resolves store-specific product ids through Unity Gaming Services, which nothing initialized. `Initialize()` now calls `UnityServices.InitializeAsync()` first (no-op if the game already did it), with a 10 s cap; a failure or timeout is only a warning, since purchases work without it. The runtime asmdef now references `Unity.Services.Core` (a dependency of `com.unity.purchasing` 5).

## [1.14.4] - 2026-10-11

### Fixed
- **A purchase the player already owned closed the form with no message.** `PurchaseAsync` skips the store when the product is already owned (store order, PlayerPrefs fallback or `HasPurchasedFallback`) and returns `IsAlreadyOwned`; `BaseIAPForm.BuyNow` showed the generic "purchase completed" (which was only logged) and closed the form, so the player could not tell nothing was charged. It now shows a dedicated "you already own this, no new charge" message.
- `BaseIAPForm.ShowSuccess` (purchase completed / purchases restored) was console-only; it now goes through the new `BaseIAPForm.OnShowSuccessNotification` hook so the game can show a popup, like `OnShowErrorNotification` already did for errors.

### Added
- `PurchaseResult.OwnershipSource`: where an already-owned result came from ("store confirmed order", "PlayerPrefs fallback key ...", "HasPurchasedFallback (game save)").
- New translation term `alreadyownedmsg`, checked by the Store Checklist (18 terms).

## [1.14.3] - 2026-10-05

### Fixed
- `PurchaseFailureReason.DuplicateTransaction` ("Purchase has already been confirmed.") is now treated as **already owned** — grant the entitlement and report success — in `OnPurchaseFailed`, in `OnPurchaseConfirmed`'s `FailedOrder`, and in `PurchaseAsync` (resolves `IsSuccess = true, IsAlreadyOwned = true`) instead of surfacing a purchase error.
- `PurchaseResult.FailureReason` no longer collapses to `Unknown` on a failed confirmation; it now carries the real `FailedOrder.FailureReason`, so the form shows the specific message.
- `BaseIAPForm.BuyNow` no longer grants the content twice on success (it was already granted via the `PurchaseAsync` onGrantContent callback).
- `BaseIAPForm.RestorePurchases` now waits a short grace period for the asynchronously delivered (iOS) restored order before reporting "no previous purchase found".
- `EnsureInitializedAsync` resolves immediately on `OnProductsFetchFailed` instead of waiting for the full timeout.
- `IAPRestoreButton` fallback messages are now localized through `BaseIAPForm.LocalizationResolver`.

### Added
- Entitlement reconciliation: on an auth-account change the next successful fetch revokes any product the new account no longer owns; opt-in via `reconcileEntitlementsOnFetch` to also catch refunds (e.g. Google Play) on every fetch.
- Store Checklist now verifies the 17 translation terms IAPHelper looks up in I2 Localization and offers a one-click button to create the missing ones; the Setup Audit reports missing terms.

## [1.14.2] - 2026-10-05

### Documentation
- Added `AGENTS.md` documenting the UI Toolkit leading-icon convention (`ApplyIconText`/`CreateIconLabel`), with its required `.meta` file.

## [1.14.1] - 2026-10-05

### Fixed
- **Leading icons overlapping button/tab/card-title text**: an inline emoji in a UI Toolkit `Button.text` draws wider than it measures on Windows, so the label ran over the icon (e.g. "Dashboard" over the chart glyph). A leading icon is now split into its own element with a reserved `min-width` for buttons, dashboard tabs and card titles.

## [1.14.0] - 2026-10-05

### Added
- `IAPLog`: a persistent log of everything IAP-related, kept from app start (800 entries). It captures every `[IAP...` Unity log line automatically and is written to directly by `BaseIAPForm`. `IAPLog.ToText()`, `SaveToFile()` (persistentDataPath/iap-log.txt) and an optional `IAPLog.ShareHandler` for native sharing.
- Debug overlay "IAP Log" card now shows the whole log (150 newest lines, selectable) with Copy, Save, Share (when a handler is set), Errors-only filter and Clear. "Copy Diagnostics Report" now includes the log.
- Detailed logging of the decisions behind a purchase: the store id each product maps to (and which store branch the build compiled), why `HasPurchased` is true or false (`DescribeOwnership`: store order, PlayerPrefs key or `HasPurchasedFallback`), the product and store id being purchased, how every translation was resolved, and whether an error reached the popup hook or only the console.

### Fixed
- Fixed UI Toolkit debug overlay rendering broken square glyphs (`□`) for close, maximize, and action buttons by replacing unicode emojis/symbols with standard ASCII text.
- Restore on Android/Amazon/Editor reported success before the store answered: `FetchPurchases()` is asynchronous, so `BaseIAPForm` checked `HasPurchased` too early and showed "no previous purchase found" even for a purchase the store owned. Restore now waits for the fetch result (15 s timeout) before completing.

## [1.13.1] - 2026-09-26

### Fixed
- Setup Audit no longer reports "2 IAPHelper components found" when a scene only holds an instance of a project prefab that was already counted.
- Setup Audit no longer flags `autoRestorePurchases = False` when `autoConfigurePlatformRestore` is on (the runtime sets it per platform in `Awake`); it now reports a Pass.
- Setup Audit tab: the per-finding copy buttons and severity badge now sit in a fixed-width column, so rows line up whether or not a finding has an AI prompt.

## [1.13.0] - 2026-09-26

### Added
- `IAPHelper.globalEvents`: every IAPHelper event as an Inspector UnityEvent in one place (`onInitialized`, `onConnectionFailed`, `onProductsFetched`, `onProductsFetchFailed`, `onPurchasesFetched`, `onPurchasesFetchFailed`, `onPurchasePending`, `onPurchaseSuccess`, `onPurchaseFailed`, `onPurchaseCancelled`, `onPurchaseDeferred`, `onPromotionalPurchaseIntercepted`, `onRestoreStarted`, `onRestoreCompleted(bool)`, `onEntitlementGranted(id)`, `onEntitlementRevoked(id)`). A listener that throws is logged and does not abort the store flow.
- Inspector "Events" card shows how many global events and per-product granted/revoked events have listeners wired.

### Fixed
- The "Global Lifecycle Events" card in the Inspector was always empty: it bound six fields that never existed on `IAPHelper`. It now binds the real `globalEvents`.
- Inspector header badge was hardcoded to `v1.8.0` (and the Dashboard fell back to it); both now show the real package version.

## [1.12.0] - 2026-09-26

### Changed
- Minor release that bundles the 1.11.x work (Setup Audit copy / AI-prompt buttons, `OnRestoreSuccess`, I2 translation fix) under a new tag so projects installed from git pick it up: bump the tag in `Packages/manifest.json` (`...UnityIAPHelper.git#v1.12.0`) and let Unity re-resolve.

## [1.11.1] - 2026-09-26

### Added
- Setup Audit tab: "Copy Report" (Markdown), "Copy AI Fix Prompt (all)" (one prompt covering every warning/failure), and per-finding copy / AI-prompt buttons.

## [1.11.0] - 2026-09-26

### Fixed
- `BaseIAPForm.Translate` never resolved I2 terms (it returned the raw key, e.g. "nopreviouspurchasefound"): the reflection lookup required an exact `GetTranslation(string)` signature, but I2's methods have optional parameters. It now finds the method by name and fills the optional parameters.

### Added
- `BaseIAPForm.OnRestoreSuccess()` virtual hook, called after a user-triggered Restore grants the form's product. Override it to close the dialog or refresh the UI (`OnProductAlreadyOwned` also fires when the form opens with the product already owned, so it is not suitable for closing).
- Setup Audit "Restore Purchases" checks: warns when no Restore button/wiring exists (Apple guideline 3.1.1), and warns for each `BaseIAPForm` subclass that does not override `OnRestoreSuccess`.
- Setup Audit warns when no error dialog is wired to `BaseIAPForm.OnShowErrorNotification`, since otherwise IAP errors (e.g. "no previous purchase found" on Restore) only reach the console and the player sees nothing.

## [1.10.0] - 2026-09-25

### Added
- Debug overlay zoom for phones: A-/A+ header buttons (0.75x-3x, saved in PlayerPrefs), a maximize button, and a mobile default zoom (`mobileDefaultScale`, now actually applied). Zoom uses a runtime clone of the PanelSettings.

## [1.9.1] - 2026-09-24

### Fixed
- Debug overlay did not render in player builds: no ThemeStyleSheet was available at runtime. The package now ships a PanelSettings + default runtime theme in Runtime/Resources/Wagenheimer (a project-level Resources/Wagenheimer/DebugPanelSettings still takes precedence).

## [1.9.0] - 2026-09-24

### Added
- **UI Toolkit In-Game Overlay (`IAPDebugOverlay`)**: Fully migrated the runtime debug HUD from legacy IMGUI (`OnGUI()`) to native UI Toolkit (`UIDocument`).
  - Sleek dark-slate design system with draggable floating window, minimize controls, and high-DPI scaling.
  - Interactive floating launcher badge (`🛒 IAP DBG`) with live store connection dot indicator.
  - Live store status badges: `STORE CONNECTED` / `DISCONNECTED`, `PRODUCTS LOADED`, and `AUTO-RESTORE`.
  - Comprehensive products catalog with ownership breakdown (Store owned, PlayerPrefs key, Fallback delegate) and live store prices.
  - Interactive simulation controls: `✓ Simulate Grant`, `✕ Revoke Local`, `↻ Revoke & Restore`, and real store purchase trigger `💳 Buy`.
  - Global QA actions: `⟳ Force Init`, `⇩ Restore All`, `🗑 Clear All Keys`, and copyable diagnostic state report.
  - Real-time event log with color-coded chips for purchases, grants, revokes, and connection callbacks.

## [1.8.1] - 2026-09-23

### Fixed
- Fixed UI Toolkit style compilation errors on element borders by applying `.iap-catalog-card` and `.iap-store-chip` USS classes.
- Fixed `ProductConfig.googlePlayId` property name reference in `IAPHelperCatalogView`.
- Fixed `AuditResult.Detail` and `FixHint` property name references in `IAPHelperAuditView`.

## [1.8.0] - 2026-09-23

### Added
- **UI Toolkit Design System**: Modernized interface with `IAPHelperCommon.uss` and `IAPHelperUIStyle.cs` featuring cards, severity badges (`pass`, `warn`, `fail`, `info`), product type pills (`Consumable`, `NonConsumable`, `Subscription`), and syntax-highlighted code boxes.
- **Modular Dashboard Architecture**: Converted `IAPHelperDashboardWindow` from legacy `OnGUI()` to UI Toolkit `CreateGUI()` hosting 4 dedicated modular views:
  - `IAPHelperAuditView`: Interactive setup audit runner with category grouping and severity filters.
  - `IAPHelperCatalogView`: Live catalog inspector displaying configured products, type badges, store SKU overrides, and entitlement listeners.
  - `IAPHelperChecklistView`: Persistent store release checklist for Google Play Console and Apple App Store Connect stored in `EditorPrefs`.
  - `IAPHelperDocsView`: Unity IAP v5 architecture guide, code snippets, and update checker.
- **UI Toolkit Custom Inspectors**:
  - `IAPHelperEditor`: Converted to native `CreateInspectorGUI()` with hero banner, product card lists, and platform auto-restore settings.
  - `IAPProductButtonEditor`: Converted to native `CreateInspectorGUI()` with catalog ID dropdown, binding status check badges, and 1-click Auto-Resolve.
- **UI Toolkit Audit Window**: Modernized `IAPHelperAuditWindow` with UI Toolkit `CreateGUI()`.

## [1.7.0] - 2026-09-20

### Added
- AI prompts for the setup audit: every Fail, Warning and actionable Info finding now carries a ready-to-paste task (`AuditResult.Prompt`) that states the reason, the evidence and the expected automatic fix, and asks the agent to explain the cause, apply the safest fix and re-run the audit to confirm.
- Dashboard: a per-item "Copy AI prompt" button and a "Copy AI prompt (N)" summary action that bundles every pending warning/error into one prompt. Same actions added to the legacy verification window.

### Fixed
- Dashboard: the version badge and the "Installed Version" line were hardcoded to 1.2.0; both now read the real installed package version.

## [1.6.0] - 2026-09-19

### Added
- Auto-installs `com.wagenheimer.packagehub` via git if missing, using a zero-dependency Editor bootstrap assembly (`PackageHubBootstrap`). Installing this package now pulls in PackageHub automatically, with no manual manifest edits or scoped registry required.

### Changed
- Reverted the `com.wagenheimer.packagehub` OpenUPM registry dependency added in 1.5.5: it required every consumer to configure a scoped registry manually, which defeats the "install one package, get everything" goal. The git-based auto-bootstrap replaces it.

## [1.5.5] - 2026-09-19

### Changed
- Re-added `com.wagenheimer.packagehub` as a proper semver dependency (`1.0.4`) now that it is published on the [OpenUPM registry](https://openupm.com/packages/com.wagenheimer.packagehub/). Consumers need the `com.wagenheimer` scope added to their `scopedRegistries`.

## [1.5.4] - 2026-09-18

### Fixed
- Removed `com.wagenheimer.packagehub` from `dependencies` in package.json: UPM does not support a git URL as a dependency version, which made this package fail to resolve/update in any consuming project. PackageHub must still be added directly to the consumer's manifest.json.

## [1.5.3] - 2026-09-18

### Changed
- Standardized menu item priorities under `Tools > Wagenheimer > IAP Helper` (base priority 120) for cohesive editor grouping and ordering.
- Updated `com.wagenheimer.packagehub` dependency to `v1.0.4`.

## [1.5.2] - 2026-09-18

### Changed
- **Centralized Update Management**: Replaced standalone update checker with dependency on `com.wagenheimer.packagehub` (`UnityPackageHub`). Updates, changelogs, and package management are now handled centrally through the unified Wagenheimer Package Hub.

## [1.5.1] - 2026-09-18

### Changed
- **Update Window Redesign**: Complete visual overhaul of `UpdateAvailableWindow` with modern slate header banner, pill badge, version diff card (`Installed: vX.Y.Z ➔ Latest: vA.B.C`), rich-text markdown release notes parser (`✦ Added`, `✔ Fixed`, `⚡ Changed`, styled bullets), and fixed layout scrolling.
- **Multi-Version Release Notes**: Enhanced `ExtractVersionNotes` in `UpdateChecker` to extract cumulative notes across intermediate versions and gracefully fallback to the latest changelog section instead of showing empty notes.

## [1.5.0] - 2026-09-18

### Added
- **IAPDebugOverlay: scale & maximize**: The panel is IMGUI, which doesn't respect device DPI — on phones it used to render tiny. Added `mobileDefaultScale`/`desktopDefaultScale` (auto-picked per platform), `A-`/`A+` buttons in the header to adjust it live (persisted via `PlayerPrefs`), and a `⛶` maximize toggle that expands the panel to fill the screen. The product list also grows to use the extra space when maximized.

## [1.4.0] - 2026-09-18

### Added
- **`ProductConfig.onEntitlementRevoked` (`UnityEvent`)**: Wire refund/cancellation handling per product directly in the Inspector, with zero code — mirrors `onEntitlementGranted`. Fired for both the real Apple StoreKit revocation path and `DebugRevokeEntitlement`/`DebugResetAndRestore`.
- **Inspector: live event wiring summary**: Each product's Granted/Revoked cards now list exactly which `object.method()` is bound (with a "Ping" button to select it), and show a green/red dot next to the product name — even while collapsed — so an unwired event is impossible to miss.
- **Inspector: product search**: A filter field appears once a catalog has more than 3 products.

### Changed
- **Grant/revoke bookkeeping centralized**: `IAPHelper` now funnels all revocation handling (dedup cache, PlayerPrefs fallback key clearing, event dispatch) through a single internal `RevokeEntitlement()`, shared by the real store path and the debug/QA tools.
- **Inspector & Debug Overlay redesign**: Colorful, card-based layout with a consistent accent-color palette across the custom Inspector and the in-game `IAPDebugOverlay` (F10).

### Fixed
- **Duplicate section headers in the custom Inspector**: `[Header(...)]` attributes on `ProductConfig`/`IAPHelper` fields were rendering alongside the custom-drawn section titles, showing every section name twice (e.g. "Store SKU Overrides" then "Store SKU Overrides (Optional)"). Removed the redundant attributes — every section now has exactly one title.

## [1.3.0] - 2026-09-18

### Added
- **Auto-attach `IAPDebugOverlay`**: New `enableDebugOverlay` field on `IAPHelper`. When enabled, the overlay is automatically attached in the Unity Editor and Development Builds — no scene setup or code required. Controlled via the **Debug & QA** section in the Inspector.

### Changed
- **Audit performance**: `IAPHelperAudit.FindAllComponents` no longer opens every project scene via `EditorSceneManager.OpenScene`. The audit now scans prefabs and any currently open scenes only, eliminating editor freezes on large projects. Full multi-scene scan is available as an explicit opt-in ("Re-run Audit" after opening the relevant scenes).
- **Dashboard opens instantly**: `IAPHelperDashboardWindow.OnEnable` no longer auto-runs the audit. The Setup Audit tab shows a prompt with a "Run Setup Audit" button, so the window opens without delay.
- **Menu cleanup**: Removed the duplicate `Window/Wagenheimer/IAP Helper Dashboard` menu item. Dashboard is now accessed exclusively via `Tools/Wagenheimer/IAP Helper/Dashboard`.
- **Inspector toolbar**: Replaced the manual "Add Debug Overlay" button with a read-only status label showing whether the overlay is currently active. Overlay attachment is automatic via the `enableDebugOverlay` field.
- **Audit fix hint**: "No IAPHelper found" fix hint now says to add the component to the persistent Main/Bootstrap prefab — no longer suggests `AddComponent` in code.
- **Product Catalog tab**: Updated the "no IAPHelper found" message to guide users toward using a Bootstrap prefab instead of a manager scene.

## [1.2.0] - 2026-09-17

### Added
- **Zero-Code Prefab UI Components**:
  - `IAPProductButton`: Drop-in component for UI prefabs that binds to buttons, localized price labels, title, description, loading indicators, and owned badges with configurable behavior when owned (disable, hide, custom badge).
  - `IAPRestoreButton`: Platform-compliant restore button that automatically appears on iOS/macOS (mandated by Apple App Store Review Guideline 3.1.1) and auto-hides on Android/Amazon.
  - `IAPDebugOverlay`: Universal in-game runtime debug menu for Development Builds and Editor, allowing real-time store inspection, simulated purchases, fallback clearing, and store testing for all products.
- **Multi-Product Engine & Inspector Rewards**:
  - `ProductConfig.onEntitlementGranted` (`UnityEvent`): Wire game unlocks and currency rewards per product directly in the Unity Inspector without writing C# boilerplate.
  - `ProductConfig.playerPrefsFallbackKey`: Optional automatic local save key for non-consumable products, checked seamlessly by `HasPurchased()`.
  - Fallback metadata fields (`titleFallback`, `descriptionFallback`, `priceFallback`) for offline display and Editor UI design.
  - `IAPHelper.autoConfigurePlatformRestore`: Automatic platform-aware auto-restore configuration.
- **Unified Editor Dashboard (`Window > Wagenheimer > IAP Helper Dashboard`)**:
  - **Setup Audit**: Project-wide static verification with severity filtering, fix hints, and Markdown export.
  - **Product Catalog**: Live visual table of configured products across platforms.
  - **Store Release Checklist**: Interactive pre-flight checklist for Google Play, App Store Connect, and Amazon with local `EditorPrefs` persistence.
  - **Docs & Updates**: Built-in GitHub update checker and documentation links.
- **Apple & Store Platform Extensions**:
  - `OnPromotionalPurchaseIntercepted`: Intercepts Apple App Store page promotional purchases and safely calls `ContinuePromotionalPurchases()` to prevent order stalls.
  - `OnEntitlementRevoked`: Listens to Apple StoreKit 2 refund/revocation events, clearing local ownership and fallback keys automatically.
  - `PresentAppleCodeRedemptionSheet()`: Helper to display the Apple promo/offer code redemption sheet.
  - Subscription verification: checks `subscriptionInfo.IsSubscribed() == Result.True` for active subscriptions.
- **Custom Modern Inspectors**:
  - `IAPHelperEditor`: Redesigned inspector with status diagnostics and visual product management.
  - `IAPProductButtonEditor`: Catalog dropdown selector, binding status badges, and 1-click component auto-resolve.

## [1.1.1] - 2026-09-17

### Fixed
- `IAPHelperAudit` could throw **"It is not allowed to open a scene in a read-only package"** when a scene
  bundled inside an installed package (under `Packages/...` or resolved into
  `Library/PackageCache/...`) was picked up by `AssetDatabase.FindAssets("t:Scene")`. Scene and prefab
  scanning is now restricted to paths under the consuming project's own `Assets/` folder.
- `IAPHelperAudit` reported a false **"No IAPHelper component found"** (and, as a result, false "productId
  doesn't exist in any catalog" failures for every purchase form) whenever `IAPHelper` was instantiated
  purely via `gameObject.AddComponent<IAPHelper>()` in code rather than placed as a serialized component on a
  prefab/scene — a fully supported and common pattern. The audit now also detects that pattern via a source
  scan and, when found, reads the component's default product catalog from a temporary scratch instance
  instead of failing.
- Localized the entire package (Runtime, Editor, README, CHANGELOG, `IAP-CHECKLIST.md`) to English; it
  previously mixed English API/doc-comments with Portuguese runtime log messages and Editor tooling text.

## [1.1.0] - 2026-09-17

### Fixed
- **Purchases could get stuck as "Pending" forever.** Granting content and confirming the order
  (`ConfirmPurchase`) depended on a local listener created inside `PurchaseAsync`, which unsubscribed once the
  purchase resolved or after a 60s timeout. If the store's confirmation arrived later than that — app
  minimized during native checkout, pending/deferred payment, slow 2FA — nothing in the project would call
  `ConfirmPurchase`/grant the content again, even in future sessions. Typical symptom: "I bought it and
  nothing happened" / content/ad gates never lift even though the payment confirmed.

### Added
- `IAPHelper.OnEntitlementGranted` (`Action<string>`): a permanent event, fired once per product, that
  replaces the need to grant content from a temporary UI listener. Covers live purchases, restore on boot,
  and re-fetch on app resume.
- Granting and confirming pending purchases is now done centrally in `IAPHelper`
  (`HandlePurchasePending` / `HandlePurchasesFetched`), regardless of whether any `BaseIAPForm` is open on
  screen.
- Automatic purchase re-fetch (`FetchPurchases`) on app resume (`OnApplicationPause` / `OnApplicationFocus`),
  with a small debounce window — recovers orders that confirmed while the app was minimized in the store's
  native checkout.
- `IAPHelperAudit` / **Tools > Wagenheimer > IAP Helper > Verify Setup...** window: automated project audit
  (product catalog, each form's `productId` cross-referenced against the catalog,
  `HasPurchasedFallback`/`OnEntitlementGranted` wiring, `com.unity.purchasing` version, this package's
  version). Also runs headless via
  `-executeMethod Wagenheimer.IAPHelper.Editor.IAPHelperAudit.RunHeadlessAndLog` for CI or AI agents without
  access to the Editor UI.
- `IAP-CHECKLIST.md`: a full checklist (automated + manual, including the items that only exist in the
  Google Play / App Store consoles) and a dedicated investigation guide for AI agents.

### Changed
- `PurchaseAsync` no longer grants content directly from the `OnPurchasePending` event; it now listens to
  `OnEntitlementGranted` only to sync UI feedback. The public API did not change —
  `BaseIAPForm` and existing game code keep working without modification.

## [1.0.0] - 2026-09-06

### Added
- Initial UPM package release for Unity IAP v5 (`com.unity.purchasing 5.4.3+`).
- Two-step purchase confirmation architecture (`PendingOrder` -> grant content -> `ConfirmPurchase`).
- Safe asynchronous initialization with timeout protection (`EnsureInitializedAsync`).
- Entitlement checking and restore transaction support across iOS and Android.
- In-Editor automated update checking and one-click package updater window.
- Decoupled `HasPurchasedFallback` hook for seamless game save integration.
