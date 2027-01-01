# Sales and returns progress ledger

## Report and document redesign — 2026-12-27

| Check | Status | Evidence |
| --- | --- | --- |
| Contract detail | PASS | Added batch identity, quarantine, opened-piece lineage, authorization-before-aggregation, hierarchy total, and cost lineage rules to `REPORT_DOCUMENT_REDESIGN_CONTRACT.md`. |
| Financial summary permission alignment | PASS (source + focused contract tests) | Catalog declares `reports.executive.read`; only Admin/CLevel see the report. Catalog visibility and generic PDF export checks passed 8/8 across Admin, CLevel, ERPAdmin, Accountant, and WarehouseClerk. |
| Reports UI source syntax | PASS | Fixed a literal `` `r`n `` inserted between report rows; `node --check frontend/app.js` passed. |
| Financial summary Reports row and role visibility | PASS (source + focused contract tests) | Added the PDF/XLSX row to Reports; limited it to Admin/CLevel to match the executive API policy; removed the stale Accountant exposure. Corrected malformed English/Arabic dictionary entries. `node --check` passed for app.js and both dictionaries; focused financial-summary tests passed 8/8. |
| Financial summary Reports UI role visibility | PASS (mocked browser UI) | `npx playwright test e2e/financial-summary-report-access.spec.js --project=chromium --workers=1` passed 1/1. Admin saw PDF and XLSX; ERPAdmin did not see the row. This test uses mocked APIs and does not certify live authorization or artifact generation. |
| Shared grouping and cost contract | PASS (design decision recorded) | Approved one selected hierarchy level per eligible export, typed single-level Excel data, permission-before-aggregation, receipt-layer split for mixed costs, and weighted product unit cost over contributing physical units. |
| Stock actual cost source | BLOCKED by data lineage | Supply receipt lines store landed unit cost, but inventory receipt operation lines currently store null UnitCost; merged inventory batches retain only the first CreatedFrom receipt operation. Reliable per-receipt stock cost cannot be shown from current batch rows. |
| Live Reports UI preview and localization | PASS (read-only ERPAdmin UI) | Refreshed the served frontend (`app.js?v=20261227-reports-redesign-r2`) and reviewed the live Reports page. Settlement labels render as Outstanding/Settled in English and مستحق التحصيل/مسدّد in Arabic; export-log report labels are localized in Arabic. ERPAdmin correctly has no financial-summary row. No export or data-changing action was performed. |
| Four-level item grouping implementation | NOT EXECUTED | Group-level selector and grouped export generation across eligible item-level outputs remain outstanding. Source shapes differ; stock detail must be extended from batch and opened-piece records before batch-level counts can be accurate. |
| Reports live UI and generated-file review | PARTIAL | Live ERPAdmin page and localization were reviewed in English and Arabic. No grouped export exists yet, and no PDF/XLSX artifact was generated or inspected. Admin/CLevel live authorization and artifact review remain NOT EXECUTED. |

## Merchant batch history hierarchy — 2026-12-27

| Check | Status | Evidence |
| --- | --- | --- |
| Product, SKU, and expiry grouping | PASS (source review) | Shared renderer groups existing endpoint rows by product and SKU, sums their physical-piece values for higher-level totals, preserves each expiry row's existing remaining value, and orders expiry rows earliest-first. |
| Operation history and disclosure accessibility | PASS (independent source review) | SKU history groups same-operation batch allocations, sorts newest-first, retains source/lot/expiry details, and uses native keyboard-operable disclosures with visible markers. |
| English and Arabic presentation | NOT EXECUTED | Localized helper copy changed; live RTL visual check remains pending. |
| Served asset and browser workflow | BLOCKED | `http://localhost:3001/ready` timed out and `docker compose ps` did not respond. C: initially had 0 free bytes; purging the reproducible pip package cache restored about 84 MB. No containers, volumes, or database data were changed. |
| ChangeOut inclusion | BUSINESS-RULE-QUESTION | Existing endpoint counts confirmed ChangeOut pieces in ReturnedPhysicalPieces. Clarify whether to keep those entries in this ledger history or change the contract. |

## Operation detail presentation — 2026-12-27

| Check | Status | Evidence |
| --- | --- | --- |
| English operation detail UI | PASS (scoped) | Authenticated ERPAdmin browser opened Exchange, Return, and Retail sale details. Saw operation-specific columns, lens SKU attributes, and operation amounts of 0.00, 0.00, and 800.00 respectively. |
| Refreshed English and Arabic labels | PASS (scoped) | Served `/app.js?v=20261227-operation-details-v4`; reopened Exchange details with Package and explicit Packs/Pieces labels. Arabic RTL showed localized operation amount and detail columns. |
| Cost authorization and linked receipt source | PASS (source and focused contract) | Corrected Piece-unit mapping; focused backend contract passed 1/1 with Piece, mismatch, ambiguity, zero cost, and denied roles. Independent reviewer approved the backend correction at source level. Live authorized-cost UI remains unverified. |
| Corrected API image refresh | BLOCKED | `docker compose build lensee.host` published the corrected API without compile errors, then image export stalled with C: reporting 0 free bytes. Attempted removal of a reproducible temp Docker updater was rejected by automatic policy review. Build was stopped; running API remains the earlier image. |
| All detail screens and authorized cost UI | NOT EXECUTED | Supply shipment, Stocktake, all operation types, Admin cost display, and responsive layouts require a complete role/UI pass. |
| Scope-wide GREEN | BLOCKED | Scoped browser checks and a focused contract test do not certify the full scope. |

## Current validation snapshot — 2026-12-09 (Africa/Cairo)

| Check | Status | Evidence |
| --- | --- | --- |
| Host compile after API image failure | PASS | Fixed the stale `allowReturnException` reference; source/batch allocation remains traceability, while product-wide physical sales gate Returns and Changes. Source allocations cannot exceed their physical line. `dotnet build backend/Lensee.Host/Lensee.Host.csproj --no-restore -v:minimal`: 0 errors; existing warnings remain. |
| API image build and refresh | PASS | `docker compose build lensee.host` produced `lenseehost:latest` from the final source; `docker compose up -d --no-deps lensee.host` recreated only the API service. |
| Development stack startup | PASS | `db` healthy, API `/ready` healthy (PostgreSQL reachable, no pending EF migrations), frontend `http://localhost:3001/` returned HTTP 200. Existing `pgdata` volume was attached, not removed or reset. |
| Product-wide return safeguard and privileged discrepancy path | PASS | Backend contract verifies recall draft above the product balance reaches the QuantityExcess gate and Admin can confirm with an audit reason. Full-suite result is recorded below after completion. |
| Ordinary Return source allocation | PASS | Contract regression creates a linked Return with `normalQuantity: 0` and verifies its physical source allocation is persisted. Exact sale/batch links are capped for traceability; product-wide eligibility is checked separately. |
| Recall lifecycle history and grouped report notes | PASS | Regression checks preserve no-stock notes through reopen and completion, and report tests assert all grouped legacy resolution and approval notes are returned. |
| Grouped recall UI | PASS | Current mocked Playwright suite: 3/3 passed, including unknown-history warning, per-SKU quantities, Admin confirmation, and warehouse approval request. Mock-only evidence. |
| Full backend suite | PASS | 341/341 passed, 0 skipped after source traceability and receiving-warehouse fixes; `backend/Lensee.Tests/TestResults/product-return-final.trx`. Existing compiler/analyzer warnings remain. |
| Admin isolated role/auth UI/API matrix | PASS (scoped) | 4/4 previously passed in the separate `admin-cert` stack. This stack image predates the latest fixes. |
| ERPAdmin isolated role/auth UI/API matrix | PASS (scoped) | 4/4 previously passed in the separate `erp-cert` stack. This stack image predates the latest fixes. |
| Historical Admin selected business UI flows | FAIL (one issue; repaired) | 17/18 passed in the earlier run. After wholesale completion, CRM merchant Detail showed “The workspace request failed” although the API requests returned HTTP 200. Trace: `test-results/operations-sales-return-ch-51fb7-il-is-an-immediate-checkout-chromium/trace.zip`. |
| CRM renderer root cause | PASS (diagnosed and fixed) | Authenticated Chromium logged stage `render-detail`: `ReferenceError: formatDate is not defined` from `renderMerchantBatchHistoryTable` while formatting a source allocation expiry. The app imports `formatDateOnly as renderDateOnly`; corrected the call to `renderDateOnly(allocation.expiryDate)`. This same shared renderer serves both merchant Detail and standalone Batch history. |
| CRM + merchant ledger UI regression | PASS (isolated current-source QA) | `e2e/crm-history-ui.spec.js`: 1/1 passed against authenticated `company-cert` with a completed sale. UI created stock and a wholesale sale, opened Detail, opened standalone Batch history, checked product/expiry/6 physical pieces, then loaded the Payments merchant account and statement and verified the sale reference and 250.00 balance. Arabic RTL detail also passed. QA-only fixture and account; no shared DB writes. |
| CRM maintenance and Arabic history regression | PASS (isolated current-source QA) | `e2e/catalog-crm.spec.js --grep 'crm:'`: 2/2 passed (merchant validation, edit, deactivate/reactivate, notes, detail, Arabic RTL history). |
| Adjacent wholesale workflow regression | PASS (isolated current-source QA) | Existing `e2e/operations-sales-return-change.spec.js --grep 'wholesale requires Confirm'`: 1/1 passed through Confirm → Ship → Receive → Complete, then opened CRM merchant Detail. |
| Payment collection workspace regression | PASS (mocked API only) | `e2e/payments-workflow-ui.spec.js`: 1/1 passed through merchant balance view, collection/review controls, and Arabic labels; this is supplemental UI evidence and not live ledger certification. |
| Current instance refresh | PASS | Rebuilt and recreated only `lensee_web`; `http://localhost:3001/ready` reports Healthy and no pending migrations. Served `index.html` references `/app.js?v=20261209-crm-history-format-fix`, and served app asset contains the corrected date-only formatter. Isolated QA frontend received the same two changed assets. |
| Shared-company authenticated Chrome repeat | NOT EXECUTED | `mcp__cua_repl` could not initialize its kernel assets (`The system cannot find the path specified`). The observed shared-dev failure is explained by the same renderer defect and current assets are updated, but no fresh authenticated interaction against Ghazali was available. |
| Expiry recall count and merchant account reconciliation | PASS (read-only inspection) | Ghazali 2028-12-31 recall group shows 30 + 5 + 5 = 40 known physical pieces, with legacy BLUE SKU quantities separately flagged unknown; no recall rows changed. Merchant posted entries reconcile 645,500 debit − 331,950 credit = 313,550, matching the Payments UI; no ledger rows changed. |
| Live grouped recall/return/exchange UI and persisted stock/account/report state | NOT EXECUTED | Current isolated stacks were built before the latest source changes; the current changes have backend and mocked UI coverage only. |
| Shared-company simulation, exhaustive role certification, and Finance differential | NOT EXECUTED | Not claimed. Admin/ERP parity evidence is limited to the scoped role suites; Finance behavior is not certified live. |
| Independent final review | PASS (narrow source-allocation fix) | Read-only review approved the source allocation and cross-warehouse opened-lot correction with no remaining concrete blocker. Overall refactor review remains pending for UI and authenticated end-to-end certification. |
| GREEN certification | BLOCKED | The scoped CRM UI defect is repaired and isolated browser regressions pass. Broader requirements remain: shared-company repeat, live cross-role recall/return/exchange and reports, exhaustive role certification, and independent overall review. No production containers or data were used. |

## Environment and safety

Separate `admin-cert` and `erp-cert` Compose projects were provisioned with independent databases, networks, ports, and volumes. Production containers and the pre-existing `lensee-e2e` resources were preserved. The prior stacks are not evidence for the latest code because they were built before the final changes. No shared-company environment was created, no production test transactions ran, and no credentials are recorded here.

Implementation completion is distinct from live workflow certification. The partial manual and scenario matrix record observed behavior and unexecuted checks separately.

## 16 December — current certification checkpoint

| Stage | Result | Evidence |
| --- | --- | --- |
| Discover and baseline | PASS, scoped | [Certification](business-certification/CERTIFICATION.md) |
| Implement and integrate | PASS, scoped | [Defects](business-certification/DEFECTS.md) |
| Validate | PASS, scoped | Release 355/355; [focused company run](business-certification/browser/run-Company-Focused-20261216070314/result.txt) |
| Independent review | PASS, scoped | [Independent ERPAdmin replay](business-certification/INDEPENDENT_FINAL_ERPADMIN_RETEST.md) and payment projection review |
| Green | BLOCKED | Full company day, exhaustive role parity and manual coverage remain open |

## 23 December — Change workflow repair checkpoint

| Check | Status | Evidence |
| --- | --- | --- |
| Business-rule decisions | PASS | User approved zero-value same-product exchanges for all Change operations (SR-09) and locking recall-prepared returned lines, merchant, and location (SR-10). |
| Source implementation | PASS, scoped | Preserved recall returned lines and allocation snapshots; maintained MainWarehouse Pieces stock options; selected expiry/lot now flows to piece issuance and allocation snapshots; row-specific ChangeIn availability; merchant-linked original-sale selection; recall edit locks/default replacement side; Change payment and unit-price UI removed; Change draft confirmation gate retained; backend now rejects nonzero prices/payment method and enforces per-product piece parity. |
| Focused backend contracts | PASS | MainWarehouse Pieces option and selected replacement batch contracts: 2 passed. The full requested `Recall|Change` filter completed 36/36 with a clean `--no-build --no-restore` rerun. Two old recall test fixtures were corrected to select existing in-stock replacement expiries. |
| Frontend syntax | PASS | `node --check frontend/app.js`. |
| Docker API/frontend rebuild | BLOCKED | C: had 0 bytes free during `docker compose up -d --build lensee.host frontend`; the API publish stalled. Build command was stopped. Docker cache inspection did not return; no cache, database, volume, or container was removed. Existing services remained running. |
| Current-source browser verification | BLOCKED | Read-only inspection showed the existing served build still had Change payment and unit-price controls. The browser was not refreshed to new assets because the rebuild did not complete. Existing operation drafts were left untouched. |
| Shared-company operation edit/confirm and persisted-state verification | NOT EXECUTED | New API/frontend build is now served; controlled browser workflow and persisted-state checks remain. Existing browser drafts were not changed. |

## Merchant account repair planning — 2026-12-24

| Check | Status | Evidence |
| --- | --- | --- |
| Sale-origin collection decision | PASS, contract only | Owner chose to retain the selected sale code as source reference while applying posted money to the shared merchant account under opening-first/FIFO. Direct account collections remain unlinked and financial closure remains a manual, manager-reviewed step. See MC-06–07. |
| Coverage review | PASS, source review only | Identified direct allocation reads in operation resolution, refund capacity, classification and KPI; merchant orders hard-code collections allocated to zero; opening preview repeats aggregate remainder per obligation; closure reconciliation lacks a clear follow-up path. These are repair candidates, not validated runtime defects. |
| Implementation and UI certification | NOT EXECUTED | The plan is recorded in MC-B1–B5. No code, persisted data or production state was changed in this planning step. |

## 23 December — Docker recovery and served build

| Check | Status | Evidence |
| --- | --- | --- |
| C: recovery | PASS, limited | Free space was about 1.1 GB after the user cleared space; Docker Desktop remained unresponsive. After WSL shutdown and restarting Docker Desktop's own processes, C: showed about 3.1 GB free. No cache or user file was removed. |
| Docker/WSL recovery | PASS | `docker-desktop` returned to Running; `docker info` responded. Compose services `lensee.host`, `db`, and `frontend` returned. The existing `lenseeproduction_pgdata` and data-protection volumes remained present and attached. |
| API/frontend rebuild | PASS | `docker compose up -d --build lensee.host frontend` built both images and recreated API/frontend only after the DB reported healthy. API `/ready` returned Healthy with PostgreSQL reachable and no pending EF migrations. |
| Served frontend asset | PASS | `http://localhost:3001/` references `/app.js?v=20261223-change-workflow-repair-v1`; that asset returned HTTP 200. |
| Current-source UI verification | BLOCKED | CUA kernel initialization failed with missing kernel assets after recovery; no UI action was performed and existing drafts remain untouched. Browser-level verification is still required. |

## Approved Change exchange allowance rule — 2026-12-24

| Check | Status | Evidence |
| --- | --- | --- |
| Business-rule decision | PASS | User approved SR-11: Change exchanges are exempt from the ordinary sold-piece return allowance. SR-09's equal physical-piece requirement per product, zero-value rule, and same-product rule remain active. |
| Implementation and validation | NOT EXECUTED | No implementation or validation is claimed for the exchange allowance exemption. Backend, UI, and live workflow checks remain outstanding. |

## Merchant account implementation checkpoint — 2026-12-25

| Check | Status | Evidence |
| --- | --- | --- |
| Contract | PASS | English Plan approved by owner; `MERCHANT_ACCOUNT_IMPLEMENTATION_CONTRACT.md` freezes opening-first FIFO, source trace, approval-time effect, and closure cancellation semantics. Owner will reset testing database separately; no database reset was performed here. |
| Service and workflow code | IN PROGRESS | Merchant account posting, preview, classification, collection source/approval snapshot, closure cancellation/audit and frontend integration are being implemented. No live certification claimed. |
| Independent source review | FAIL | Reviewer found settlement column mislabeled as collections, missing sale source on account statement, and cancellation audit not shown in history. Owners are correcting these findings. |
| Build | PASS, interim | Host build completed with 0 errors before latest integration edits. Rebuild required after final changes. |
| UI/API/database certification | NOT EXECUTED | Current production containers are running but were not refreshed or used for testing; isolated QA flow remains to run on final build. |
# Merchant account route in operation forms — 2026-12-27

- Decision: MC-UI-02. Frontend now selects Merchant account when a merchant is chosen for wholesale or in-person retail sales; merchant returns display the account route while keeping their later settlement flow. Change and online retail behavior remain scoped out.
- PASS: `node --check` for `frontend/app.js` and `e2e/operations-return-flow.spec.js`; frontend localization checker; focused `git diff --check`.
- BLOCKED: focused Playwright browser check exited with a Node heap allocation failure. C: had about 250 MB free. The computer-use browser kernel also failed to initialize. No authenticated UI, request, or persisted-state certification is claimed.
- NOT EXECUTED: frontend container refresh and live sale/return settlement chain. No persistent data or Docker volumes were removed.
- Independent source review found a sale-to-Change transition that could retain a hidden payment choice. The implementation now clears that choice and excludes Change from payment-method serialization. The reviewer confirmed the focused source issue is resolved; browser and persisted-state certification remain pending.
- Development frontend refresh: PASS for the current running `lensee_web` container. Docker image build was BLOCKED before compilation by a Windows paging-file error from the Docker credential helper. The five changed static assets were copied into the running frontend container; their SHA-256 hashes match the workspace files. `/en/` serves `app.js?v=20261227-merchant-account-route-v1`, `/ready` returned 200, and API/database container IDs were unchanged. This in-container update is temporary until the frontend image can be rebuilt; authenticated browser workflow certification remains NOT EXECUTED.

# Merchant account as sole eligible sale payment route

- Approved decision MC-UI-03. Wholesale and in-person retail forms show Merchant account as the sole visible choice after selecting a merchant. Server create/update/revision validation requires that route; online retail, Return settlement, and Change remain on their existing paths. Existing records are untouched until saved.
- PASS: host build (0 errors), focused Operations endpoint contract (1/1), focused Chromium UI regression (1/1), frontend source syntax and diff checks.
- PASS: rebuilt and recreated only `lensee.host` and `frontend`; `/ready` returned 200; served `app.js` hash matches source and `/en/` references `20261227-merchant-account-only-v1`.
- Independent source review: PASS for rule scope, online exception, revision validation path, and unchanged Return/Change paths. NOT EXECUTED: authenticated live sale and return workflow with persistence comparison; GREEN not claimed.


## Report/document hierarchy redesign — 2026-12-27 implementation checkpoint

| Check | Status | Evidence |
| --- | --- | --- |
| Shared grouping model | PASS, source/build | Four selected levels; item detail includes physical quantities, cost completeness, cost layer, quarantine, and unknown batch status. Product average is computed per physical piece; SKU actual cost stays tied to unit and receipt layer. |
| Eligible output catalog | PASS, source/build | Item-level report/document catalog entries advertise Product, Product+batch, SKU, and SKU+batch; financial summary remains a money-only Reports export. |
| Backend grouping exports | PASS, build only | Generic report exports and operation bill, supply landed cost, and stocktake summary accept and require a selected level. Host build: 0 errors (353 warnings). No export was run. |
| Stock source handling | PASS, source/build | Product/SKU rows use stock balances; batch rows use inventory batches/opened piece lots. Batch reserved/available quantities are unavailable where exact allocation is not stored. |
| Frontend selection | PASS, syntax only | Reports and eligible official-document rows expose a localized grouping selector and pass the selected value to export endpoints. `node --check` passed for app/i18n files. |
| Preview table alignment | NOT EXECUTED | Existing on-screen preview tables have not yet been changed to redraw by the selected grouping. This remains an implementation gap before completion. |
| Live API/UI certification | NOT EXECUTED | Containers are running, but no image refresh, catalog request, export, or authenticated UI workflow was performed. Persistent state was not changed. |
| Tests | NOT EXECUTED | No test suite was run. |
| Independent implementation review | IN PROGRESS | Reviewer source review requested; no reviewer result received yet. |

## Report/document hierarchy redesign — follow-up validation status

- PASS: Grouping preview rendering was added for stock, operations, supply, and merchant expiry-recall report tables. It uses the selected level and marks the preview as the current page; exports apply that level to the selected export scope.
- PASS: Host build after final backend model/adapter changes completed with 0 errors (353 warnings). Frontend and localization syntax checks and focused `git diff --check` completed successfully.
- PASS: The independent source review confirmed the product-batch location key and level-specific generic item columns are now corrected. It still flags that batch source quantities need runtime reconciliation and equal-priced receipt layers merge; generated output and UI were not inspected.
- BLOCKED: Served app refresh and authenticated UI/export certification. C: has about 160 MB free. Docker reports 229 MB of reclaimable build cache; it was removed as reproducible cache, but free space did not recover. API/frontend/DB containers remain running and unchanged; no database or persistent volume was touched.
- NOT EXECUTED: Test suites, live catalog/API checks, exports, role-specific UI verification, and persisted-data reconciliation.

## Report/document hierarchy redesign — source hardening checkpoint

- PASS: Stock hierarchy source now rolls up persisted `InventoryBatch` and `OpenedPieceLot` rows, explicitly adds unknown-batch rows for aggregate packs without recorded batch identity, counts active loose-piece holds as reserved, exposes quarantined pieces separately at product/SKU level, and reports non-quarantined batch totals that exceed balance totals. Source behavior was checked against `StockLedgerService`: receiving/stocktake update batches and balances, pack reservations move balance availability without reducing batch on-hand, and pack opening transfers sealed packs to linked opened-piece lots.
- PASS: Supply grouped data no longer converts historical packs with current catalog pieces-per-pack; physical-piece counts and per-piece averages are marked unavailable because shipment lines do not persist that conversion snapshot. Unit landed cost and per-line source reference remain available.
- PASS: Direct operation-bill, supply-landed-cost, and stocktake-summary PDF/XLSX routes now require a grouping level; their Reports UI direct-print path prompts for the level. Cost-layer source references are business references (`operation number / line n` or `shipment number / line n`), not raw UUIDs.
- PASS: Latest host build completed with 0 errors (360 warnings). Frontend syntax checks and focused `git diff --check` passed. No test suite was run.
- INDEPENDENT SOURCE REVIEW: Reviewer confirms the stock/quarantine/hold/mismatch behavior above and no source UUID is output. Equal-cost distinct receipt layers still merge, which is outside the explicit mixed-unit-cost split trigger but may reduce receipt traceability.
- NOT EXECUTED: Live UI/catalog/API/export verification, artifacts inspection, and persisted data reconciliation. C: remains about 160 MB free, and the running API/frontend/database containers remain unchanged.

## Report/document hierarchy redesign — route coverage and level-specific tables

- PASS: Legacy `/stock.csv`, `/operations.csv`, and `/supply.csv` paths now require and apply one selected hierarchy level. Direct operation bill, supply landed-cost, and stocktake-summary routes also require a level; the UI direct-print action prompts before requesting those documents.
- PASS: Supply, stocktake, and merchant expiry-recall document tables now omit columns that do not belong to the selected level. Supply rows with no persisted pieces-per-pack snapshot keep physical-piece totals and per-piece averages unavailable. Recall previews/exports preserve merchant, SKU/batch context, and unknown legacy-unit status.
- PASS: Latest Host build completed with 0 errors (347 warnings). Frontend app and dictionary syntax checks plus focused diff checks passed. Test suites were not run.
- NOT EXECUTED: Generated XLSX/CSV/PDF inspection and served UI/API verification remain outstanding because the running containers cannot be refreshed safely with current C: capacity (~180 MB free). Existing containers and persistent database remain untouched.

## Report/document hierarchy redesign — latest source review checkpoint

- PASS: Stock table labels now distinguish recorded batch/pack quantities from balance availability/reservations; Product and SKU totals roll up the same selected detail rows, including explicit Unknown rows where aggregate non-quarantined packs lack batch identity. The most recent Host build completed with 0 errors (361 warnings); frontend syntax and focused diff checks passed.
- REVIEW: Independent reviewer flagged pack-source labeling; the label is now “Recorded packs” (translated in Arabic). Final independent confirmation is pending.
- NOT EXECUTED: Running API/frontend refresh, live catalog and role verification, generated CSV/XLSX/PDF inspection, and persisted balance reconciliation remain pending. C: capacity remains below the safe container rebuild threshold; current services and database are unchanged.

### 2026-12-27 Reports redesign live refresh checkpoint
- Release publish copied to the running API container after a complete `/app` backup at `artifacts/overnight/runtime-backup-reports-redesign`; database container and volume were not restarted or changed.
- API readiness is healthy (`/ready` HTTP 200; PostgreSQL reachable; no pending migrations). Frontend assets copied from source and all five served asset requests returned HTTP 200.
- UI-first check: logged-in ERP administrator opened Reports; analytical reports, official documents, four-level selectors, and export log rendered. Preview loaded. Grouping selection/export/download not yet exercised; this checkpoint records partial UI evidence only.
- Validation remains NOT EXECUTED for automated tests and actual file generation; no workflow certification claim.
- Follow-up UI evidence: selecting Product changed Stock preview to grouped rows with product-level labels (`Recorded packs`, `Loose pieces`, `Total pieces`, `Available pieces`, `Reserved pieces`, `Quarantined pieces`). Attempting PDF with no level showed the expected “Choose a product detail level” validation. Selecting Product and exporting CSV completed successfully; UI showed “Report downloaded”, docket filename `Stock_2026-12-27.csv`, and export log incremented to 21. Product grouping/export was observed; the other three levels and remaining document outputs are not yet certified.

### 2026-12-27 Reports redesign catalog and hierarchy verification
- Catalog inventory: 13 outputs. Analytical reports: financial summary (PDF/Excel), stock (PDF/Excel/CSV), operations (PDF/Excel/CSV), payments (PDF/Excel/CSV), supply (PDF/Excel/CSV), merchant balances (PDF/Excel/CSV), merchant expiry/recalls (PDF/Excel/CSV). Documents: operation bill (PDF/Excel), payment receipt (PDF), cash receipt (PDF), supply landed cost (PDF/Excel), merchant statement (PDF/Excel), stocktake summary (PDF/Excel).
- Item grouping is exposed on stock, operations, supply, merchant expiry/recalls, operation bill, supply landed cost, and stocktake summary. Product, Product+batch, SKU, and SKU+batch are available when the item selection is applicable. Financial summary, payments, merchant balances, payment/cash receipts, and merchant statements do not use product hierarchy.
- PASS, live UI preview: Product+batch, SKU, and SKU+batch selections rendered their corresponding product/SKU/batch columns in the Reports workspace. Product-level Stock CSV export was completed earlier through the UI. Explicit refresh preserved the selected level and grouped preview.
- PASS, source: after report data reload, the frontend reapplies the selected grouping to report previews. Financial summary export row and localized preview loader are present in the source.
- BLOCKED, live access: Financial Summary UI/export could not be checked as the current ERP administrator because the catalog is restricted by `reports.executive.read`. No Admin session was available in this check. The output remains visible in the catalog source and is not item-level.
- NOT EXECUTED: Direct official-document generation/inspection for operation bill, supply landed cost, and stocktake summary; generated PDF/XLSX inspection; Admin/ERPAdmin role differential; Arabic live UI; automated tests. No test suite was run. Export log is the only observed persistent side effect of the completed UI export.

### 2026-12-27 Grouped operation-bill export attempt
- PASS, UI selection: chose completed operation `OP-20261227050024-839`, selected SKU+batch, and clicked its XLSX export control. The export docket displayed `operation-bill`, English, XLSX, then `Rendering the official document…`.
- NOT VERIFIED: Browser control stopped responding before a completion/download state appeared. A recent-file check found no corresponding artifact in repository `outputs/`, `artifacts/overnight/`, or the user's Downloads folder. Do not count the export as generated. Runtime containers remained healthy (`lensee_web`, `lensee_api`, `lensee_db`).
- Next: resume through the Reports UI and capture a completed official-document download and inspect its contents; retain this attempt as incomplete evidence.
# Report and document redesign — implementation follow-up

- PASS: Four item hierarchy levels remain available for item-bearing reports/documents; item grouping and cost labels stay explicit. Lot numbers were removed from generated report/document tables and Reports hierarchy previews, while batch identity remains internal for grouping and expiry is shown when present.
- PASS: Grouped Operations and Supply retain operation/shipment context. Grouped Change bills split returned/replacement sides; return bills retain allocation/expiry, disposition, normal and exception quantities/values. Return source allocation units use the source line's entry mode and persisted pack-size snapshot, localized for Arabic.
- PASS: Generic export checks source row counts before aggregation; legacy Stock, Operations and Supply CSV routes enforce the same cap. Grouped previews reapply after pagination. Financial Summary's fixed route uses its fixed report key even with no query key.
- PASS: Host build completed with 0 errors (352 warnings); `node --check frontend/app.js` and focused `git diff --check` passed. Independent source review confirmed the targeted fixes. No test suite was run.
- PASS: Refreshed only API and frontend containers. API readiness is Healthy with PostgreSQL reachable and no pending migrations; frontend index and `/app.js?v=20261227-reports-redesign-r5` returned HTTP 200. Database container ID remained unchanged.
- BLOCKED: Post-refresh Reports UI review. Computer-use bridge failed during kernel initialization (`failed to write kernel assets`), so no browser interaction was performed against the refreshed build.
- NOT EXECUTED: Final generated PDF/XLSX/CSV file inspection, live role differential, Financial Summary export under an executive account, and English/Arabic browser review. The earlier UI completion state for one Operation Bill XLSX predates this final refresh and is not treated as current-build certification.

## 2026-12-28 Reports page and export-route verification

- PASS: Focused backend report/document tests: 45 passed, 0 failed.
- PASS: Reports page Playwright checks: 2 passed. Verified role-gated Financial Summary row and all four item hierarchy selections. Confirmed no visible lot-number field in the grouped Stock preview. These UI checks use mocked API responses.
- PASS: Rebuilt API and frontend only. `/ready`, frontend index, and the `20261227-reports-redesign-r5` bundle returned HTTP 200. Database container stayed running with its prior ID; no database reset or migration was performed.
- PASS: Direct document and legacy CSV routes now use the shared string parser for grouping selection, avoiding enum query-binding incompatibility. Missing and invalid levels return the documented validation response.
- NOT EXECUTED: Authenticated live Admin/ERPAdmin workflow, final generated-document content inspection, and English/Arabic live browser review. Source review does not substitute for these checks.

## 2026-12-28 Final report redesign verification

- PASS, code: Stock grouping now treats Location as the outermost dimension for Product, Product+batch, SKU, and SKU+batch. Location is the first column in the preview and generated Stock tables. Missing catalog links stay visible with an explicit uncatalogued label and stable short SKU reference.
- PASS, code: SKU+batch exports omit product-level average-cost columns. Supply rows with no recorded cost data show “Cost unavailable” and no actual unit-cost value; they do not convert missing cost into zero.
- PASS, unit tests: 50 focused tests passed across `ReportsEndpointContractTests`, `DocumentRendererTests`, `DocumentTranslationTests`, and `ReportItemHierarchyTests`. Coverage includes location separation at all four levels and splitting different SKU actual costs by receipt layer.
- PASS, mocked browser: 3 Reports page checks passed for Financial Summary role visibility, location-first grouping at all four levels, no lot-number text, and Arabic SKU LTR isolation.
- PASS, isolated Admin UI: The full business-day UI scenario passed, followed by the Reports export workflow. The Reports UI generated and downloaded 30/30 expected CSV, Excel, PDF, receipt, statement, bill, landed-cost, and stocktake outputs; no output was blocked or failed.
- PASS, artifact inspection: All 30 indexed Admin files existed and were nonempty. Text extraction found no standalone lot label or lot-number field. All 20 Stock SKU+batch rows had Product and SKU values and preserved two distinct locations. Stock and Supply SKU+batch headers omitted inapplicable average-cost columns. The tested Arrived Supply record had no recorded costs and displayed “Cost unavailable” with a blank actual unit cost.
- PASS, isolated UI: Admin, CLevel, and ERPAdmin confirmed the intended Financial Summary row visibility. Admin downloaded PDF and Excel; CLevel saw the row; ERPAdmin did not. Admin and ERPAdmin each exported Stock CSV at all four levels. These stacks use different isolated databases, so their row counts are not a parity comparison.
- PASS, isolated Arabic UI: Arabic Stock preview showed Location first and placed the SKU reference inside its own LTR element.
- PASS, runtime: Isolated API readiness and frontend HTTP checks passed after refresh. Shared development database and existing certification volumes were preserved. A Compose naming mistake briefly stopped only the isolated Admin review API/web containers; the DB remained healthy and the stack was restored using its explicit stack ID and preserved secrets.
- NOT EXECUTED: A populated recall export and a live mixed-cost shipment were unavailable in the QA datasets. The recall export downloaded with headers only; mixed-cost splitting is covered by the hierarchy unit test but not by a generated live mixed-cost artifact. Arabic PDF/Excel bodies were not independently inspected.

## 2026-12-28 Acceptance gap follow-up

- PASS, live Admin UI: The reported missing Location column is now present in generated Stock documents. Fresh CSV, XLSX, and PDF exports were generated for Product, Product+batch, SKU, and SKU+batch. All 12 files place Location before Product and contain no lot-number field. This verifies the current output; no additional source change was needed in this follow-up.
- PASS, live Admin UI and artifact inspection: Arabic and bilingual Stock PDF/XLSX plus Financial Summary PDF/XLSX were generated (8 files). Arabic Stock Excel uses `الموقع` as its first table column; bilingual Stock Excel uses `الموقع / Location`. PDF text extraction found Arabic labels in each file. Neither Stock language/format contained lot text.
- PASS, live UI automation: `e2e/reports-live-languages.spec.js` completed with 1 passed. The test downloaded the 8 language-format files listed above.
- NOT EXECUTED: Arabic/bilingual official operation-bill, landed-cost, and stocktake documents. The operation-bill selection was unavailable in the attempted UI flow, so no successful export is claimed.
- NOT EXECUTED: Populated merchant recall content and a live mixed-cost receipt-layer document. The current recall dataset is empty and no live mixed-cost receipt example is available; grouping logic remains unit-tested, but this does not close rendered-artifact acceptance for those data cases.
- Scope boundary: Full app-wide Admin/ERPAdmin parity remains outside this report redesign acceptance review. Report-specific Financial Summary visibility and Stock export behavior are covered in the preceding evidence.
- Test harness repair: `e2e/business-document-languages.spec.js` no longer hardcodes obsolete `54001/54002` ports or selects a stale December operation fixture; it reads the isolated stack port and selects a current operation from the Reports UI. `node --check` and focused diff checks pass. The live test is NOT EXECUTED in this continuation because the process-scoped QA login secret is absent. The native browser bridge also failed during kernel initialization, so no manual UI substitute was available.
- NOT EXECUTED: Application-wide Admin/ERPAdmin role parity certification is separate from this report redesign. Only report-specific Stock export access and the intended Financial Summary difference were live checked.

## 2026-12-28 generated document acceptance follow-up

- PASS, UI-first data setup: Admin created a current expiry-tracked sale through `RecallSale` and a received shipment/count through `SUP-STK`; both Playwright UI scenarios passed. The official-document language test now selects those current UI records instead of depending on the stale December operation fixture.
- PASS, live Admin UI: the Reports UI ran “Fetch recalls now” and showed the generated active recall. The report export included one populated recall row in CSV, XLSX, and PDF for English, Arabic, and bilingual modes.
- PASS, live Admin UI after isolated API refresh: `e2e/business-document-languages.spec.js` passed. It downloaded 39 expected files: operation bill, supply landed cost, and stocktake summary in PDF/XLSX across three languages; Stock and Financial Summary in PDF/XLSX across three languages; and populated merchant recalls in CSV/PDF/XLSX across three languages. All 39 expected files exist and are nonempty. The temp folder also contains nine earlier-format copies from the previous test revision.
- PASS, artifact inspection: extracted text from the generated PDFs, CSVs, and XLSX files contains no lot-number field. The populated recall CSV contains one data row per language. Bilingual Excel headers are paired English/Arabic. The supply file shows the actual product row and “Cost unavailable” for missing supplier/import/landed cost inputs rather than rendering default zeros as known costs.
- PASS, cost presentation correction: the supply line renderer now treats null supplier unit price and absent import-cost records as unavailable. Direct shipment documents use explicit “Supplier product subtotal,” “Allocated import cost,” and “Landed cost total” labels. Generic and grouped supply exports apply the same completeness rule. Focused contract/translation tests passed (18 passed earlier; the expanded missing-cost test passed again after adding the generic route assertion).
- PASS, isolated runtime: rebuilt and force-refreshed only the `admin-review` API container. `/ready` returned Healthy and the QA database container ID stayed unchanged. The latest live language matrix ran against that refreshed API.
- REMAINING: No UI path currently records a supplier line unit price: Supply creates `UnitPrice = null`, and inventory batches merge identical SKU/location/lot/expiry receipts while retaining only the first source operation. Therefore there is still no live mixed actual-cost receipt-layer example to certify for Stock; layer splitting remains covered by unit tests. Do not claim live actual/average acquisition-cost behavior until authoritative per-line and per-receipt cost lineage can be entered and preserved.
- SCOPE: Full app-wide Admin/ERPAdmin capability parity remains separate from this report redesign; report-specific financial-summary visibility and Stock exports are already verified.

## 2026-12-28 acceptance review continuation: supply cost semantics

- PASS: Independent review identified that shipment-level import totals and per-item allocations have different completeness requirements. Report rows now preserve whether an import-cost record exists. Generic Supply exports label the shipment-level amount `Import cost total`; grouped item tables retain `Allocated import cost` and expose it only when all shipment lines have supplier unit prices.
- PASS: Per-item allocated and landed amounts are suppressed as `Cost unavailable` unless the shipment has import-cost records and every line has a recorded unit price. This also prevents persisted default-zero allocations from being shown as known values. Shipment-level `Import cost total` remains visible when explicit import cost records exist.
- PASS: Focused `SupplyLandedCostExport_ShowsUnavailableWhenSupplierAndImportCostsAreMissing` test passed (1/1) for both official and grouped XLSX paths. Translation coverage now includes `Import cost total`.
- REMAINING: The live app still cannot capture supplier unit prices on Supply lines, and receipt cost-layer lineage is insufficient for live mixed-cost Stock outputs. Related average/actual acquisition-cost acceptance remains open until data capture and lineage support it.
- PASS: Rebuilt and refreshed only the isolated `admin-review` API. Health returned Healthy and the QA database container ID was unchanged. The Reports UI language workflow passed again (1/1) and regenerated all 39 expected English, Arabic, and bilingual outputs.
- PASS: The newest 39 files are nonempty. Text extraction across CSV, XLSX, and PDF found no lot-number fields. English, Arabic, and bilingual Supply XLSX files contain `Import cost total`, `Allocated import cost`, `Landed cost total`, and `Cost unavailable` where line-level prices are missing.
- PASS: Independent review requested direct coverage where an import-cost row exists but supplier line prices are absent. Added that second fixture: report JSON retains the $777.25 shipment cost and marks per-line allocations null; both official and grouped XLSX exports contain the $777.25 total, distinct cost labels, and unavailable line-cost text. Focused Supply and translation suite passed 7/7.
- Note: This entry supersedes earlier generic statements that all Supply cost columns share one completeness check and earlier notes saying Arabic/bilingual official document exports were not executed. The current 39-output matrix includes those official documents and was rerun against this cost correction.

## 2026-12-28 full Reports-page export sweep

- PASS: The live Admin Reports page sweep completed with 1 test passed. It clicked all 30 visible export actions: 20 analytical report files and 10 official document files across their available formats. The index recorded 30/30 as downloaded with no blocked or failed actions.
- PASS: All 30 artifacts were present and nonempty. Extracted PDF/XLSX/CSV text contained no lot-number fields. Stock CSV, XLSX, and PDF each contained the Location column.
- PASS, source inventory: The shared payment handler has three additional PDF titles: Collection Receipt for non-cash collection drafts, Refund Receipt for CashRefund records/adjustments, and Adjustment Voucher for other financial adjustments. It also renders catalogued Payment Receipt or Cash Collection Receipt for the appropriate main payment, installment, cash draft, and cash-record branches. Contextual print buttons route those record IDs through the handler.
- NOT EXECUTED: Live generation was not independently repeated for each dynamic payment document branch. These variants have contextual print actions but no separate Reports-page picker rows.
- Note: This English full-action sweep was expanded by the latest all-language/all-hierarchy matrix below; the earlier 39-file language subset is superseded for catalog entry/format/language coverage.

## 2026-12-28 full catalog format, language, and hierarchy matrix

- PASS: The authenticated live Admin Reports UI workflow completed all 252 expected catalog outputs: 30 registered format actions × three languages, with all four grouping levels for each item-bearing output. The Playwright test passed in 2.5 minutes. The index contains 252 downloads, zero failed actions, and zero blocked actions.
- PASS: All 252 unique artifacts existed and were nonempty. Text extraction found zero lot-number fields. Every Arabic and bilingual file contained Arabic text; every bilingual file contained English.
- PASS: For Stock, CSV and XLSX place Location first across all four grouping levels and three languages. PDF headers place Location first across all levels; Arabic/bilingual RTL layouts were visually inspected at all four levels.
- PASS: The isolated API had already been rebuilt/refreshed and reported Healthy; database container ID remained unchanged. Shared development data and older QA volumes were preserved.
- REMAINING: Mixed receipt-layer acquisition costs still lack live data because supplier unit prices and exact receipt lineage are unavailable. Live generation of dynamic Collection Receipt, Refund Receipt, and Adjustment Voucher branches remains NOT EXECUTED. Full application Admin/ERPAdmin parity remains outside report-redesign scope.
- Scope remains: live mixed-receipt acquisition costs need authoritative supplier-price input and receipt-layer lineage; full Admin/ERPAdmin parity remains outside this report-redesign review.

## 2026-12-28 payment compatibility document branch follow-up

- PASS, endpoint contract test: `PaymentReferencesTests.ReferenceLookup_ResolvesCanonicalAndLegacyAliases_AndReceiptEndpointsRenderSupportedRecordTypes` seeds a non-refund `BalanceReduction` adjustment and smoke-renders seven payment record types in English and Arabic, including collection, cash, refund, CashRefund adjustment, and non-refund adjustment records. It checks PDF status/signature/size and asserts document-key filename prefixes plus canonical references. Focused result: 1 passed, 0 failed.
- PASS, independent source review: the filename-key mapping and generated-reference assertions match `BuildEnterpriseDocument` and `DocumentFileNameGenerator` for all seven fixture records.
- Test correction: an initial assertion expected the route's static basename; the generator actually emits the document-key prefix, canonical reference, date and extension. The assertion was corrected to that contract and the focused test rerun passed.
- LIMIT: The test does not assert variant title text, translated content, layout, or contextual UI print action.
- NOT EXECUTED: Authenticated live UI generation of Collection Receipt, Refund Receipt, and Adjustment Voucher through their contextual print actions. Existing isolated review stacks are running without this process's login credentials; existing QA volumes were preserved and no replacement/reset stack was started.

## 2026-12-28 acquisition-cost acceptance architecture audit

- PASS, source audit: Supply line persistence supports nullable `UnitPrice`, but the current Supply request/editor has no supplier-price field and `BuildShipmentPartsAsync` always stores null. Receipt operation lines set `UnitCost = null`; `ReceiveSupplyBatchAsync` merges by location/SKU/lot/expiry; Stock report details currently have no cost projection.
- PASS, architecture review: Existing opened-piece and reservation allocations preserve source batch IDs, but this is insufficient to recover remaining quantities after merged receipts. A second independently mutable layer balance would require transaction/reconciliation guarantees.
- PASS, independent plan review: Candidate architecture is a receipt-cost layer with immutable movement allocations, synchronized atomically with physical inventory mutations. Historical untraceable stock remains unknown cost. Review identified required policy coverage for FEFO, transfers, reservations, pack opening, returns/exchanges, stocktakes, quarantine, cancellations, reversals and duplicate commands.
- BUSINESS-RULE-QUESTION, not approved: Confirm supplier-price unit/currency; shipment cost allocation basis; and cost-layer behavior for returns, stocktake gains/losses, transfers, and post-receipt corrections. Candidate choices are recorded in `SESSION_DECISION_REGISTER.md` and `MASTER_BACKLOG.md` separately from approved requirements.
- NOT EXECUTED: Supply UI walkthrough or authenticated cost-entry workflow; the computer-use browser kernel failed during initialization, and the isolated QA process credentials are unavailable here. No QA volume or database was reset.

## 2026-12-28 payment contextual print mocked UI follow-up

- PASS, mocked Playwright UI: e2e/payment-references-ui.spec.js now mocks the current grouped /payments/history-records contract and exercises contextual print actions for a payment installment, cash receipt, refund record, and financial adjustment. Focused run passed 1/1. The fixture uses intercepted APIs and does not certify an authenticated live UI or generated PDF content/layout.
- NOT EXECUTED: Live contextual generation of the dynamic Collection Receipt, Refund Receipt, and Adjustment Voucher branches remains open; no live UI credentials are available in this process.


## 2026-12-28 Stock Location export content regression

- PASS, API contract test: StockExport_AllScopeIncludesRowsBeyondTheInteractivePageLimit now checks actual CSV exports at Product, Product+batch, SKU, and SKU+batch levels. Each response has Location as the first column before Product and no lot-number column. Focused dotnet test run passed 1/1.
- SCOPE: This is API/export-content regression evidence. The previously recorded live UI downloads and artifact inspection remain separate evidence for XLSX/PDF and visual layout.


- Test strengthening: The API contract fixture adds the same SKU at a second location. The passing assertion confirms both locations appear in every selected level and the repeated SKU remains two rows in the SKU export. This proves location separation for the CSV API contract fixture; it does not replace the all-format artifact inspection or live browser evidence.


- Final fixture review: The test resets its shared factory before seeding and verifies the repeated SKU appears under each named location with its seeded quantity. Focused result after this revision: PASS, 1/1. The header assertion specifically rejects a Lot number heading; lot-field absence across generated artifacts remains supported by the separately recorded artifact inspection.


## 2026-12-28 Reports contract-suite acceptance follow-up

- PASS: Full `ReportsEndpointContractTests` passed 22/22 after the Stock Location two-location CSV regression was added and Supply export fixtures were isolated by date. Missing-cost export verifies its seeded SKU row is present; the shipment-level import total fixture no longer aggregates a second seeded shipment.
- Review scope: The Supply XLSX checks verify labels and expected values occur in workbook XML, but do not assert exact cell-to-row associations. This suite is API contract evidence; live UI and visual artifact checks are recorded separately.

## Payments state review, first implementation pass

- FAIL, Administrator browser baseline. Payments History showed stale accountant and Admin review labels. Reports showed PAY-000000000012 with 1,800.00 remaining against a settled refund of 900.00.
- PASS, build and API contract regression. ReportsEndpointContractTests passed 28/28, including six report and History cases. The local host and frontend were rebuilt, restarted, and passed readiness. PostgreSQL and migration readiness were healthy.
- PASS, independent review of the scoped state logic. The review narrowed the change to resolved cases and verified that report workflow status and audit events retain their recorded values. This does not certify the full workflow.
- BLOCKED, post-change authenticated browser repetition. The signed-in Chrome connection dropped and native Chrome inspection timed out. Export downloads, Arabic browser display, and role parity were NOT EXECUTED.
- Open follow-ups are recorded in PAYMENTS_STATE_REVIEW.md. No production deployment or historical payment rewrite was performed.

## Payments state review, continuation

- PASS, signed-in Administrator baseline repetition for the first pass. History showed the three settled returns, the recorded gateway refund, the failed deliveries and the explicitly cancelled payment under their expected labels. The inspected report rows showed zero collection remaining for the resolved cases.
- PASS, the updated ReportsEndpointContractTests suite passed 28/28. The reserved-refund case leaves 650 outstanding after a 200 settlement and a 50 approved waiver. A 300 reservation and a 25 pending waiver do not extinguish the claim.
- PASS, Chromium regression with a controlled response shows 650 remaining, 300 reserved and 200 settled in the Approval inbox. The shared local dataset had no positive open entitlement for an authenticated replay of that case.
- Independent code review approved the scoped implementation subject to validation. The change derives presentation amounts and adds no assessments, allocations or postings.
- PASS, rebuilt local UI as Administrator. Payments History showed FIFO remaining of 6,000 and 2,800 for PAY-000000000001 and PAY-000000000002, with the recorded workflow displayed separately. Both report balances agreed. The Approval inbox showed zero remaining for zero-value and settled rows, including the recorded 350 gateway settlement.
- PASS, Payments report in English and Arabic. PAY-000000000010 showed quoted delivery fee 80, quoted COD charge 20 and zero remaining to collect. PAY-000000000013 showed only the quoted COD charge of 20. The CSV export docket reported completion. Downloaded CSV contents, PDF, XLSX, other roles and a signed-in positive open refund were NOT EXECUTED.

## Signed-in positive refund and CSV verification

- PASS, isolated `lensee-payment-refund-qa` stack using the local refactor build, with its own PostgreSQL volume and sign-in. Seeded a confirmed return with a 900 entitlement and a separate failed delivery with quoted fees. Submitted a 300 cash refund request from the signed-in Administrator Approval inbox. The service returned HTTP 201.
- PASS, after browser reload the Inbox showed 900 remaining, 300 reserved, and 600 available. The Payments report showed zero remaining to collect, 900 return settlement remaining, and Review pending. Read-only database verification confirmed one pending 300 refund request, zero settled, and zero related Finance postings.
- PASS, downloaded the Payments CSV from the signed-in Reports page and parsed both rows. OP-QA-REFUND-001 exported 900 return settlement remaining, zero collected, zero remaining to collect, and ReviewPending. OP-QA-DELIVERY-001 exported 80 quoted delivery fee, 20 quoted COD charge, zero remaining to collect, and Failed delivery.
- Evidence is in `artifacts/overnight/payment-refund-qa`. The isolated refund is still open for inspection. The shared dataset was untouched.

## Dev merchant operation resolution consistency

- PASS, live Administrator UI baseline and post-change check. Payments History showed PAY-000000000001 with FIFO remaining 6,000. The sale-origin collection form resolved OP-20261220071158-963 and displayed 6,000 remaining with an expected opening-balance allocation of 6,000.
- PASS, local host build with zero errors. The dev host image was rebuilt and restarted, and readiness was healthy. The operation resolver now obtains merchant liability and remaining from MerchantAccountService.GetOperationCollectionCapacityAsync. Its missing projection case returns no capacity instead of turning a missing dictionary entry into zero.
- Remaining MC-B1–B5 work is tracked in MASTER_BACKLOG.md. This verification covers the operation lookup; it does not certify the broader merchant lifecycle.

## Merchant financial closure lifecycle consistency

- PASS, UI-first Administrator inspection in the shared dev environment. The Ghazali Merchant account showed the approved sale proposal and two durable cancellation records linked to the 27/12/2026 03:06:01 posted account activity. Both reopened sales show their FIFO balances (6,000.00 and 2,800.00) and the new `Open for settlement` label in Orders and mini-invoices.
- PASS, read-only PostgreSQL inspection. Both historical proposal items remain `Approved` in history, both cancellation rows reference the same posted movement and retain `previous_decision = Approved`, and both active operation closure fields are `Open` with no active proposal id. No dev records needed corrective writes.
- PASS, focused Operations UI inspection of OP-20261220071158-963 after host rebuild. Operation detail shows business status `Completed` separately from financial closure `Open for settlement`.
- PASS, host and frontend container builds; host readiness reports PostgreSQL healthy and no pending migrations. The affected services were refreshed without restarting the database.
- IMPLEMENTED: Operations, merchant-order and Payments response paths now use one resolver; if a stored closed sale has a verified positive current FIFO remainder, its effective status is `Open`. Removed the obsolete `ReconciliationRequired` UI state and updated the existing contract expectations. The merchant order table now labels finalized sales as financially open or closed separately from operation workflow status.
- NOT EXECUTED: Automated test suite and Arabic browser repetition. No payment or account movement was created during this pass.

## Manual financial-closure operation selection restored

- IMPLEMENTED: Added a read-only closure-options route while keeping the existing eligible-sales route contract intact. The merchant closure panel can show finalized open sales in FIFO order; it enables manual selection only for sales with zero current remaining, and explains why positive-balance rows are disabled. Submission still creates a manager-review request.
- PASS: Host and frontend container builds; `node --check` for the changed app and both locale dictionaries; dev readiness reports PostgreSQL healthy with no pending migrations. Only the host and frontend containers were refreshed.
- BLOCKED: Signed-in browser verification of the restored candidate rows. The computer-use browser runtime failed during reinitialization (`failed to write kernel assets: path not found`) after the dev containers were refreshed. The code exposes selectable zero-balance rows and disabled positive-balance rows, but the new panel state was not observed in the live UI during this pass.

## Ghazali account remaining-balance investigation

- UI baseline (from the signed-in Administrator session before the browser runtime failed): Merchant account showed total sales 10,390.00, net collected 10,500.00, remaining owed 127,940.00, and a posted opening receivable of 136,350.00. The two recently reopened sales therefore retained their full 6,000.00 and 2,800.00 FIFO remaining amounts.
- PASS, read-only database trace: 18,300.00 in posted collections minus 7,800.00 in posted cash refunds yields 10,500.00 net collected. There are 10,390.00 of sale charges, 7,800.00 return credits, 7,800.00 refund payouts, and 500.00 of balance reductions. The latest 10,000.00 and 300.00 collections have recorded allocations to `OpeningBalanceCharge`; the latter retains its OP-20261227032523-173 source-sale reference.
- BUSINESS-RULE-QUESTION: Is the 136,350.00 opening receivable a legitimate debt that should be paid before in-app sales, as MC-01 specifies, or should this dev record be corrected through an audited reversal/replacement? The opening entry is `Posted`, dated 27/12/2026, has a blank description, no source reference, and was created and approved by the same ERPAdmin. Current evidence does not establish whether its amount is valid.
- BLOCKED: Current signed-in UI repetition because the computer-use browser runtime fails to initialize. No postings, account corrections, or historical allocation rewrites were made during this investigation.

## Zero-value return settlement lifecycle

- PASS, signed-in Administrator Payments UI baseline. Six confirmed 0.00 EGP return rows showed `Held` / “Unlinked return held” while each had 0.00 remaining and no available settlement action.
- IMPLEMENTED: Added terminal `NoSettlementRequired` for confirmed returns whose recorded normal and exception values are both zero. New confirmed zero-value returns use this status; read paths normalize eligible legacy rows; settlement, waiver, and gateway-refund paths reject the terminal state; English and Arabic UI show “No settlement required.” Positive, reserved, ambiguous, and failed-delivery reconciliation cases retain their current review paths.
- IMPLEMENTED: Payments migration `20261228110000_AddNoSettlementRequiredReturnState` updates the status constraint and reclassifies only zero-amount, unreserved, unsettled `Held` rows. It records a payment audit event per reclassified row and does not post or alter any money movement.
- PASS, local Host publish and container image build; `node --check` passed for `app.js` and both locale dictionaries. The dev API is healthy and startup applied the migration. Read-only SQL showed 6 zero-value entitlements in `NoSettlementRequired` and 6 corresponding audit events.
- PASS, post-change signed-in Administrator UI verification on the refreshed dev app. All six previously Held 0.00 EGP returns display `No settlement required`, 0.00 remaining, the traceability explanation, and no settlement button. The focused Chromium return-entitlement UI regression passed (1/1); the outdated contradictory sale-reference assertion was removed.
- PASS, migration provenance tightened after independent review: zero settlement components and no reserved scope are required before legacy reclassification. Read-only dev SQL found no inconsistent component values among the six reclassified rows. Rollback now appends a reversal audit event. Host Release build passed with zero errors, the final published DLL hash matched the refreshed dev container, and container health returned healthy. The signed-in UI was refreshed again after this build and all six rows retained the terminal label with no actions.
- PASS, independent reviewer rechecked the inconsistent persisted-status read path and confirmed it was resolved. A new focused backend contract test passed (1/1): zero-value Return confirmation persists `NoSettlementRequired`, reads zero remaining, and rejects a settlement attempt. The focused Chromium UI regression passed (1/1). Full suite and Arabic browser repetition remain NOT EXECUTED.
- Docker Desktop recovery: WSL was shut down and Docker Desktop restarted after the engine stopped responding. All dev, QA, and certification containers returned; the shared dev database stayed healthy. Ten WSL/.NET crash dumps were moved intact to `D:\LenseeLocalRecovery\wsl-crashes-20261229`; no Docker volumes were pruned.

## Synthetic audit references and localized audit values

- IMPLEMENTED: Audit mutation capture now avoids presenting synthetic event identifiers as business references, labels system settings, replenishment actions, alert runs, and report exports with their semantic entity types, and resolves navigable records only when a real target exists and the current user has access. Added contextual before/after field labels and English/Arabic values for booleans, disposition, report types, and settings.
- IMPLEMENTED: Notification read-state PATCH requests are excluded from audit mutation capture. `MarkAllReadAsync` now materializes the visible unread set before updating it, avoiding the EF InMemory translation failure from `ExecuteUpdate` over a union query.
- PASS: Focused backend suite, 26/26 tests, including synthetic audit presentation, setting navigation, schedule and export audit writes, and notification read-state persistence/no-audit assertions. The notification regression includes an unread row for read-all and verifies both rows persist as read.
- PASS: Frontend localization checker (1,334 Arabic translations; 51 checked UI strings), JavaScript syntax checks, and `git diff --check`.
- PASS: Audit Playwright UI spec, 2/2, against the served frontend with mocked API data. This checks English/Arabic labels and synthetic-reference visibility; it is not authenticated live workflow certification.
- PASS: Local API readiness and served frontend asset hash/version verification after the prior frontend refresh; database container remained unchanged and healthy.
- PASS: Independent review found no correctness blocker in the notification read-all implementation or export resolver test. Reviewer-requested test coverage gap was closed and the focused backend suite rerun successfully.
- NOT EXECUTED: Authenticated live UI workflows for changing schedule/COD/merchant settings and exporting reports. No live user action was performed for this repair.
- FAIL (existing broader suite): Localization Playwright run was 6/8; the two failures were the Supply add-line notes selector timeout and an existing Arabic employee-created assertion that does not account for bidi isolation around the username. These are outside the changed audit surfaces and remain unresolved.
