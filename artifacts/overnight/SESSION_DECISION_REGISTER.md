# Sales and returns decision register

## Approved merchant batch history display — 2026-12-27

| ID | Approved decision | Work and validation |
| --- | --- | --- |
| SR-UI-01 | Group merchant batch history by product, then SKU, then expiry batch. Show physical-piece sold, returned, and remaining totals at product and SKU levels; show expiry batches soonest-first when a SKU expands, and show contributing operation history newest-first. Keep pending returns out and preserve the existing remaining calculation, including batches with 0 sold and positive returned pieces. | Shared CRM renderer, English/Arabic labels and focused CSS; independent source review. Runtime English/Arabic, responsive UI and actual served-asset checks remain NOT EXECUTED because the local app is unavailable. |

The current endpoint includes confirmed ChangeOut pieces in its returned total. Whether those exchange movements should remain in this ledger history is an open BUSINESS-RULE-QUESTION because the earlier sales-and-returns-only selection could exclude them.

## Approved on 2026-12-27 — operation details presentation

| ID | Approved decision | Work and validation |
| --- | --- | --- |
| OD-01 | Operation-related details tables show only fields relevant to the operation and product type. Show SKU and product, lens power/color or solution size where applicable, and lot/expiry for batch-based work. Preserve quantity breakdown and source lineage. | UI-first screen inventory; type-specific rendering; English/Arabic and role/browser checks. |
| OD-02 | Show operation amount and inventory acquisition cost as distinct concepts. Acquisition cost is visible only to roles already allowed to view cost; if any authoritative cost input is missing, show “Cost unavailable,” never a partial total or a fabricated zero. | Cost-source and permission contract; API response checks; persisted-value and UI validation. |


## Approved merchant sale payment route revision

| ID | Approved decision | Work and validation |
| --- | --- | --- |
| MC-UI-03 | For wholesale and in-person retail sales with a selected merchant, Merchant account is the sole visible and server-permitted payment route on every save, including confirmed-sale revisions. Online retail keeps its existing gateway and COD flow. Existing records remain stored until edited, when the new rule applies. Merchant returns retain their settlement route; Change remains zero value. This supersedes MC-UI-02's allowance to choose another method after selecting a merchant. | Operation form and server validation; UI, API, persistence and independent review. |


## Approved on 2026-12-27 — merchant account route in operations

| ID | Approved decision | Work and validation |
| --- | --- | --- |
| MC-UI-02 | Selecting or changing a merchant in a wholesale or in-person retail sale selects Merchant account, replacing an earlier payment choice. Removing the merchant hides that choice and clears it if selected. The operator can choose another method afterward. Online retail keeps its current payment flow. Merchant returns show Merchant account as the selected route while the existing return settlement flow handles the monetary outcome. Change remains zero value without a payment method. | Operation form UI and localization; sale and return UI scenarios, request/persistence checks, and independent review. |

This decision changes the operation form presentation and sale default. It does not certify live settlement behavior.

## Approved on 2026-12-08

| ID | Approved decision | Work and validation |
| --- | --- | --- |
| SR-01 | Merchant return and Change safeguards compare physical pieces sold and returned across all SKUs of the catalog product, regardless of lot or expiry. The sold-value cap is removed. | Return backend and multi-SKU tests; UI confirmation check. |
| SR-02 | Actual returned SKU, expiry, source sale and inventory allocation remain traceable. Unknown historical pack sizes remain unknown and trigger a manual-review warning. | History and return backend tests. |
| SR-03 | Admin and ERPAdmin confirm Returns and Changes directly with a confirmation dialog and identity audit. Warehouse operators submit for privileged approval. Recorded-sale discrepancies allow privileged confirmation with an optional reason. | Role, audit and duplicate-action tests. |
| SR-04 | Merchant history displays SKU + expiry across lots, in physical pieces, with expandable source transactions. | CRM API and UI tests. |
| SR-05 | Active recalls and notifications group by merchant + product + expiry. Per-SKU found quantities support partial return; a noted no-stock decision closes the remainder. Preserve legacy recall records. | Recall scan, resolution, notification and UI tests. |
| SR-06 | Recall exchange is optional. Blank or zero prices are accepted in all Change operations; a zero-value recall exchange requires equal returned and replacement physical pieces. | Change and recall tests. |
| SR-07 | Recall lists, reports, exports and summaries lead with merchant + product + expiry, with SKU detail. English and Arabic UI copy follow verified behavior. | Report/API/UI checks. |
| SR-08 | Employees may manually enter an actual returned expiry absent from warehouse stock on Return and ChangeOut lines while retaining existing batch suggestions, inline product-level physical-piece eligibility feedback (SR-01), and strict warehouse stock selection on outbound lines. | Backend contract, browser manual-expiry/eligibility, and live inventory/ledger/recall checks. |
| SR-09 | All Change operations, including manually created exchanges, are zero-value, same-product exchanges. Returned and replacement physical pieces must match for each catalog product. Use Return and Sale for product or monetary differences. Payment method and unit price are not part of Change. | Backend create/update/confirm contracts, UI validation and editor, and live workflow verification. |
| SR-10 | When editing a Change draft created from a merchant expiry recall, keep the recall-prepared ChangeOut lines, merchant, and location read-only. Operators may edit or add replacement ChangeIn lines; changed returned quantities require cancelling the draft and starting again from the recall. | UI edit-mode verification and source-allocation preservation tests. |
| SR-11 | Change exchanges are exempt from the ordinary sold-piece return allowance. Retain SR-09's zero-value, same-product, and equal physical-piece requirements per catalog product. | Backend create/update/confirm contracts, UI feedback and editor behavior, and live workflow verification. |

SR-10 remains active. SR-11 clarifies the allowance check for Change and does not supersede SR-09's equal-quantity rule. These are user-approved requirements. They do not certify that the implementation has passed validation.

## Merchant account consistency repair — 2026-12-24

The owner confirmed that financial closure means **zero remaining on each sale**, and that normal staff must still be able to record unlinked merchant returns and zero-value exchanges. The owner subsequently replaced the split account/operation allocation contract with a single merchant account and approved the recommended allocation order: recorded opening balance first, then sales from oldest to newest; manager approval remains for financial closure. Validation and existing-data correction remain separate work.

| ID | Contract | Validation |
| --- | --- | --- |
| MC-01 | All merchant collections, returns, refunds and financial adjustments affect one merchant account. Allocate the net posted settlement to a recorded opening receivable first, then sales oldest-first. Keep source sale/return references for traceability, not as a separate settlement ledger. Show excess as merchant credit. Do not create an opening charge from a return. | Running-account, opening-first, two-sale, excess-credit and refund tests. |
| MC-02 | A cash refund keeps its entitlement, credit, payout and finance movement linked. It reverses the corresponding return credit's net settlement effect. Pending movements never settle a sale. | Cash refund, retry and rejection tests. |
| MC-03 | *(Superseded 2026-12-29 by MC-08)* Operation Financial Closure removed completely; merchant settlement is strictly account-level. | See MC-08. |
| MC-04 | A zero-value Change is an inventory exchange, not a return settlement. Zero-value historical returns remain traceable but do not appear as actionable financial settlements. | Operations and Payments UI checks. |
| MC-05 | Existing Ghazali financial records and audit history are preserved. Any correction must be provenance-backed and must not invent a collection, refund, opening charge or return credit. | Before/after ledger totals, finance movement and per-sale status checks. |

The earlier linked/unlinked allocation proposal is superseded. Independent plan review and implementation verification must be repeated against this approved single-account contract. Existing-data repair must not manufacture financial activity.

Independent plan review on the superseding contract found one lifecycle condition essential to MC-03: if a later posted refund, charge or correction makes a previously closed sale nonzero under the same FIFO projection, the current UI must show a reopened/review-required state while retaining the manager's original approval and audit history. Proposal submission and approval both recalculate from posted entries under account lock; a stale proposal cannot pass. Pending entries and reserved-but-unpaid refunds are visible separately and never count as settlement. These are implementation safeguards for the approved zero-balance meaning of financial closure, not new money movements.

### Owner clarification — sale-origin collection

| ID | Approved behavior | Acceptance |
| --- | --- | --- |
| MC-06 | Opening collection from a sale retains that sale code as the collection's source reference in the draft, approval record, history and receipt. It reduces the merchant's shared account after posting. The source reference does not override opening-first, oldest-sale-first allocation. Show the linked sale separately from the expected and posted account allocation so neither is mistaken for exclusive settlement of that sale. | UI entry from sale and direct account, approval, receipt/reference lookup, refresh and ledger comparison. |
| MC-07 | *(Superseded 2026-12-29 by MC-08/MC-09)* A collection recorded directly on the merchant account needs no sale reference. Manual per-operation financial closure is removed. | See MC-08 and MC-09. |
| MC-08 | **Option 1 — Remove Operation Financial Closure:** Per-operation financial closure proposals, approvals, auto-reopen/cancellation machinery, 3 closure tables, 4 `OperationLog` columns, 6 API endpoints, and UI surfaces are removed completely. Merchant settlement is strictly account-level. | Backend contract/integration tests, EF migration integrity tests, and live EN/AR UI verification. |
| MC-09 | **Model A — Pure Track Separation for `MainPaymentLog`:** `payments.main_payment_logs` is exclusively for `OtherPayments` (`ClientId == null`). Merchant operations (`ClientId != null`) never create `MainPaymentLog` rows (enforced in app + Postgres `BEFORE INSERT` trigger). Historical merchant rows remain read-only (safe drain for already-submitted legacy sub-logs). `GET /api/v1/payments`, `GET /api/v1/payments/history`, `GET /api/v1/reports/payments`, and executive summary unify all real payment activity (`OtherPayments` `PAY-*` + `MerchantCollections` `COL-*`, plus real cash/adjustment records). | Backend contract/integration tests, Postgres trigger test, Reports/Receipts tests, and live EN/AR UI verification. |

These are approved contract clarifications. Implementation and live certification remain separate statuses.

### Closure lifecycle clarification — owner approved

The owner superseded the earlier `ReconciliationRequired` presentation for a sale whose approved financial closure becomes nonzero. The active closure is cancelled automatically when the posting movement reopens that sale. The prior approval remains in durable history, and the cancellation records the movement, actor and time. A new request and manager approval are required after the sale returns to zero.

A pending closure item is cancelled automatically when its sale becomes nonzero. If a later posted movement leaves the sale at zero, the request remains pending and the manager sees that movement before deciding. The manager checks the current per-sale FIFO remaining at approval. These are approved requirements; existing trigger cleanup and QA database reset are outside this implementation.


## Candidate decision — acquisition cost layer policy (NOT APPROVED)

These approved decisions close the Reports and Documents redesign's actual/average acquisition-cost policy gap. They are separate from the already approved display requirements in OD-02 and the report redesign contract.

| ID | Approved decision | Implementation evidence |
| --- | --- | --- |
| COST-C1 | Capture supplier price with an explicit unit and currency on each Supply line: EGP per sealed pack. Blank means unknown, never zero. | Supply UI/API accepts the price and unit; validation, persisted snapshot, and generated Supply/Stock outputs preserve them. |
| COST-C2 | Allocate shipment-level import/freight cost to lines by recorded supplier product subtotal. If the allocation basis is incomplete, retain the shipment total but mark per-line landed costs unavailable. | Tests cover weighted allocations, rounding/remainder handling, incomplete-price behavior, and export totals. |
| COST-C3 | Keep receipt layers with current remaining quantities and move them atomically with inventory. Consume by physical FEFO, then oldest receipt as tie-break; preserve layer identity through transfers/opened pieces; linked returns restore provable source cost; unlinked returns and count gains stay unknown; corrections use audited adjustments. | Cross-path tests cover receipts, FEFO and selected-batch issues, reservations, transfers, opened pieces, returns/changes, stocktakes, quarantine/write-off, cancellation/reversal, idempotency, and layer balances. |
| COST-C4 | Existing stock with no reliable receipt-layer evidence remains unknown-cost; no historical costs are inferred. | Migration initializes existing balances as unknown and does not backfill inferred cost. |

**Owner approval:** The user approved the COST-C1–C4 package in this conversation. A follow-up accounting detail remains open: how a post-receipt correction treats already-consumed quantities and historical operation costs. The implementation plan reviewer requires this explicit choice before the correction behavior can be frozen. Core price, allocation, layer, return, stocktake, and unknown-history decisions remain approved; approval is not evidence that implementation or certification is complete.
