const { test, expect } = require("@playwright/test");
const { installApiBase, login } = require("./support/helpers");

test.beforeEach(async ({ page }) => {
  await installApiBase(page);
});

async function installPaymentRefRoutes(page, { role = "Admin" } = {}) {
  const userId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  const auth = { accessToken: "test-token", user: { userId, role, fullName: "QA Admin", locationId: null } };
  const merchantId = "11111111-1111-1111-1111-111111111111";
  const opId = "22222222-2222-2222-2222-222222222222";
  const payId = "33333333-3333-3333-3333-333333333333";
  const colId = "2fff1904-aaaa-bbbb-cccc-1234567890ab";
  const adjId = "44444444-4444-4444-4444-444444444444";
  const subId = "55555555-5555-5555-5555-555555555555";
  const cashId = "66666666-6666-6666-6666-666666666666";
  const refundHistoryId = "77777777-7777-7777-7777-777777777777";
  const pdfRequests = [];
  let signedIn = false;

  await page.route("**/api/v1/**", async (route) => {
    const url = new URL(route.request().url());
    const path = url.pathname;
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });

    if (path === "/api/v1/auth/refresh") return signedIn ? json(auth) : json({ title: "Unauthorized" }, 401);
    if (path === "/api/v1/auth/login") {
      signedIn = true;
      return json(auth);
    }
    if (path === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (path === "/api/v1/users") return json([]);
    if (path === "/api/v1/crm/merchants") return json({ items: [{ id: merchantId, businessName: "Alpha Optics" }] });
    if (path === "/api/v1/payments/finance-account-options") return json([]);
    if (path === "/api/v1/payments/kpis") return json({ totalActivity: {}, actuallyCollected: {}, remaining: {} });

    if (path.startsWith("/api/v1/payments/references/")) {
      const q = decodeURIComponent(path.split("/").pop() || "").trim().toUpperCase();
      if (q === "COL-000000000001" || q === "COL-1" || q === "COL 1" || q === "COL1" || q === "COL-2FFF1904") {
        return json({
          kind: "COL",
          id: colId,
          reference: "COL-000000000001",
          matchedAlias: q === "COL-2FFF1904" ? "COL-2FFF1904" : null,
          amount: 1250,
          status: "PendingAdminReview",
          paymentMethod: "BankTransfer",
          transactionReference: "BANK-TX-8844",
          operationId: opId,
          operationNumber: "OP-2026-000042",
          merchantId,
          merchantName: "Alpha Optics",
          receiptReportType: "payment-receipt"
        });
      }
      return json({ title: "Not Found" }, 404);
    }

    if (path.endsWith("/receipt.pdf") || path.endsWith("/cash-receipt.pdf")) {
      pdfRequests.push(path + url.search);
      return route.fulfill({
        status: 200,
        contentType: "application/pdf",
        headers: { "content-disposition": "attachment; filename=\"receipt.pdf\"" },
        body: "%PDF-1.4\n%test"
      });
    }

    if (path === "/api/v1/reports/catalog") {
      return json([
        { key: "payments", template: "analytical", formats: ["csv", "pdf", "xlsx"], languages: ["ar", "bi", "en"], isDocument: false },
        { key: "payment-receipt", template: "document", formats: ["pdf"], languages: ["ar", "bi", "en"], isDocument: true },
        { key: "cash-receipt", template: "document", formats: ["pdf"], languages: ["ar", "bi", "en"], isDocument: true }
      ]);
    }
    if (path === "/api/v1/reports/payments") {
      return json({
        items: [{
          id: payId, reference: "PAY-000000000007", externalTransactionReference: "WALLET-TX-991",
          operationId: opId, operationNumber: "OP-2026-000042", merchantId, paymentMethod: "BankTransfer",
          totalAmount: 2000, amountPaid: 750, remainingAmount: 1250, refundDue: 0,
          settlementStatus: "PartiallyPaid", status: "PendingAccountant"
        }],
        page: 1, pageSize: 50, totalCount: 1, totalPages: 1
      });
    }
    if (path.startsWith("/api/v1/reports/") || path === "/api/v1/stocktakes" || path === "/api/v1/inventory/locations") {
      return json({ items: [], page: 1, pageSize: 50, totalCount: 0, totalPages: 1 });
    }

    if (path === "/api/v1/payments/merchant-account-payments") {
      return json({
        items: [{
          id: payId, reference: "PAY-000000000007", operationId: opId, merchantId,
          operationNumber: "OP-2026-000042", operationType: "WholesaleSale", buyerName: "Alpha Optics",
          totalAmount: 2000, amountPaid: 750, remainingAmount: 1250,
          paymentMethod: "BankTransfer", status: "PendingAccountant", lastModifiedAt: "2026-12-20T10:00:00Z"
        }],
        page: 1, pageSize: 50, totalCount: 1, totalPages: 1
      });
    }

    if (path === "/api/v1/payments/other-payments") {
      return json({ items: [], page: 1, pageSize: 50, totalCount: 0, totalPages: 1 });
    }

    if (path === "/api/v1/payments/collection-work") {
      return json([{
        id: colId, scope: "MerchantAccount", reference: "COL-000000000001", merchantId,
        operationId: opId, operationNumber: "OP-2026-000042", amount: 1250,
        movementMethod: "BankTransfer", transactionReference: "BANK-TX-8844",
        status: "PendingAdminReview", assignedToName: "QA Admin", draftedAt: "2026-12-20T11:00:00Z"
      }]);
    }

    if (path === "/api/v1/payments/adjustments") {
      return json([{
        id: adjId, reference: "ADJ-000000000003", merchantId, operationId: opId,
        operationNumber: "OP-2026-000042", adjustmentType: "CashRefund", amount: 150,
        status: "Approved", createdByName: "QA Admin", createdAt: "2026-12-20T12:00:00Z",
        refundTransactionReference: "REF-EXT-555"
      }]);
    }

    if (path === "/api/v1/payments/return-entitlements") return json([]);

    if (path === "/api/v1/payments/other-payments/history") {
      return json({
        items: [{
          id: subId, reference: "SUB-000000000009", transactionReference: "WALLET-TX-991",
          recordType: "InstallmentDrafted", operationId: opId, operationNumber: "OP-2026-000042",
          operationType: "RetailSale", buyerName: "Walk-in Buyer", paymentMethod: "Wallet",
          amount: 500, status: "Confirmed", happenedAt: "2026-12-20T13:00:00Z", actorName: "QA Admin"
        }, {
          id: cashId, reference: "CASH-000000000004", recordType: "CashReceived", operationId: opId,
          operationNumber: "OP-2026-000042", operationType: "RetailSale", buyerName: "Walk-in Buyer",
          paymentMethod: "CashHandToHand", amount: 250, status: "Completed",
          happenedAt: "2026-12-20T10:30:00Z", actorName: "QA Admin"
        }, {
          id: refundHistoryId, reference: "REF-000000000010", recordType: "CashRefund", operationId: opId,
          operationNumber: "OP-2026-000042", operationType: "RetailSale", buyerName: "Walk-in Buyer",
          paymentMethod: "BankTransfer", amount: 150, status: "Completed",
          happenedAt: "2026-12-20T12:30:00Z", actorName: "QA Admin"
        }],
        page: 1, pageSize: 25, totalCount: 3, totalPages: 1
      });
    }

    if (path === "/api/v1/payments/history-records") {
      return json({
        items: [{
          recordType: "collection", recordReference: "COL-000000000001", latestStatus: "PendingAdminReview",
          amount: 1250, paymentMethod: "BankTransfer", lastActivityAt: "2026-12-20T11:05:00Z",
          merchantName: "Alpha Optics", operationNumber: "OP-2026-000042", buyerName: "Alpha Optics",
          events: [{
            action: "MerchantAccountCollectionSubmitted", previousStatus: "Draft", newStatus: "PendingAdminReview",
            occurredAt: "2026-12-20T11:05:00Z", amount: 1250, paymentMethod: "BankTransfer", actorName: "QA Admin",
            actorRole: "Admin", merchantName: "Alpha Optics", operationNumber: "OP-2026-000042",
            scope: "MerchantAccount", reason: "BANK-TX-8844", dataJson: JSON.stringify({ amount: 1250, paymentMethod: "BankTransfer", status: "PendingAdminReview" })
          }]
        }],
        page: 1, pageSize: 50, totalCount: 1, totalPages: 1
      });
    }

    if (path === `/api/v1/payments/${payId}`) {
      return json({
        log: {
          id: payId, reference: "PAY-000000000007", operationId: opId, operationNumber: "OP-2026-000042",
          status: "PendingAccountant", totalAmount: 2000, adjustedAmount: 2000, amountPaid: 750,
          remainingAmount: 1250, refundDue: 0, pendingCollections: 0, paymentMethod: "BankTransfer"
        },
        subLogs: [{
          id: subId, reference: "SUB-000000000009", transactionReference: "WALLET-TX-991",
          amount: 500, paymentMethod: "Wallet", dateReceived: "2026-12-20", status: "Confirmed",
          draftedAt: "2026-12-20T13:00:00Z", draftedByName: "QA Admin"
        }],
        cashRecords: [{
          id: cashId, reference: "CASH-000000000004", paymentType: "CashReceived", subType: "CashHandToHand",
          transactionReference: null, amount: 250, status: "Completed",
          paymentDate: "2026-12-20T10:30:00Z", createdByName: "QA Admin"
        }],
        adjustments: [{
          id: adjId, reference: "ADJ-000000000003", adjustmentType: "CashRefund",
          refundTransactionReference: "REF-EXT-555", amount: 150, status: "Approved",
          createdAt: "2026-12-20T12:00:00Z", createdByName: "QA Admin"
        }],
        stages: []
      });
    }

    return json([]);
  });

  return { pdfRequests, colId, adjId, subId, cashId, refundHistoryId };
}

test("canonical payment references display intact, resolve old/new aliases, keep external refs distinct, and print in EN and AR", async ({ page }) => {
  const { pdfRequests, colId, adjId, subId, cashId, refundHistoryId } = await installPaymentRefRoutes(page);
  await login(page, { username: "test-admin", password: "test-password" });
  await page.goto("/#/payments");

  // Merchant account actions remain available without the retired payment queue.
  await expect(page.locator("#merchant-account-section")).toBeVisible();
  await expect(page.locator("#merchant-collection-toggle")).toBeVisible();
  await expect(page.locator("#merchant-payment-rows")).toHaveCount(0);

  // Placeholder advertises shorthand COL-1 syntax
  await expect(page.locator("#payment-reference-query")).toHaveAttribute("placeholder", /COL-1/);

  // Shorthand search COL-1 (without leading zeros) -> canonical COL-000000000001 WITHOUT legacy-alias badge
  await page.locator("#payment-reference-query").fill("COL-1");
  await page.locator('#payment-reference-search button[type="submit"]').click();
  const resultCard = page.locator("#payment-reference-result .payment-reference-result-card");
  await expect(resultCard).toBeVisible();
  await expect(resultCard).toContainText("COL-000000000001");
  await expect(resultCard.locator(".payment-reference-alias-badge")).toHaveCount(0);

  // Search by legacy alias COL-2FFF1904 -> shows canonical COL-000000000001 + alias badge + external bank ref + print button
  await page.locator("#payment-reference-query").fill("COL-2FFF1904");
  await page.locator('#payment-reference-search button[type="submit"]').click();
  await expect(resultCard).toBeVisible();
  await expect(resultCard).toContainText("COL-000000000001");
  await expect(resultCard.locator(".payment-reference-alias-badge")).toContainText("COL-2FFF1904");
  await expect(resultCard).toContainText("BANK-TX-8844");
  await expect(resultCard).not.toContainText("2904");

  // Print receipt from search result
  await resultCard.locator("button[data-print-report]").click();
  await expect.poll(() => pdfRequests.length).toBeGreaterThan(0);
  expect(pdfRequests[0]).toContain(`/api/v1/reports/payments/${colId}/receipt.pdf`);

  // Switch to Approval Inbox -> COL-000000000001 intact (never 2904) & separate BANK-TX-8844 & ADJ-000000000003
  await page.locator('[data-view="review"], button:has-text("Approval")').first().click();
  await expect(page.locator("#payment-review-rows")).toContainText("COL-000000000001");
  await expect(page.locator("#payment-review-rows")).toContainText("BANK-TX-8844");
  await expect(page.locator("#payment-review-rows")).not.toContainText("2904");
  await expect(page.locator("#financial-adjustment-rows")).toContainText("ADJ-000000000003");
  await expect(page.locator("#financial-adjustment-rows")).toContainText("REF-EXT-555");
  await page.locator(`#financial-adjustment-rows [data-print-id="${adjId}"]`).click();
  await expect.poll(() => pdfRequests.length).toBe(2);
  expect(pdfRequests[1]).toContain(`/api/v1/reports/payments/${adjId}/receipt.pdf`);

  // Switch to Payment History -> canonical SUB ref + separate external ref
  await page.locator('[data-view="ledger"], button:has-text("History"), button:has-text("Ledger")').first().click();
  await expect(page.locator("#payment-history-rows")).toContainText("SUB-000000000009");
  await expect(page.locator("#payment-history-rows")).toContainText("WALLET-TX-991");
  await page.locator(`#payment-history-rows [data-payment-id="${subId}"] [data-print-report]`).click();
  await expect.poll(() => pdfRequests.length).toBe(3);
  expect(pdfRequests[2]).toContain(`/api/v1/reports/payments/${subId}/receipt.pdf`);
  await page.locator(`#payment-history-rows [data-payment-id="${cashId}"] [data-print-report]`).click();
  await expect.poll(() => pdfRequests.length).toBe(4);
  expect(pdfRequests[3]).toContain(`/api/v1/reports/payments/${cashId}/cash-receipt.pdf`);
  await page.locator(`#payment-history-rows [data-payment-id="${refundHistoryId}"] [data-print-report]`).click();
  await expect.poll(() => pdfRequests.length).toBe(5);
  expect(pdfRequests[4]).toContain(`/api/v1/reports/payments/${refundHistoryId}/receipt.pdf`);

  // Switch to Audit -> shows PAY-000000000007 and COL-000000000001 instead of raw shortId
  await page.locator('[data-payment-view="audit"]').click();
  await page.locator("#payment-audit-rows [data-payment-history-toggle]").first().click();
  const auditDetail = page.locator("#payment-audit-rows .payment-history-detail");
  await expect(auditDetail).toContainText("COL-000000000001");
  await expect(auditDetail).toContainText("BANK-TX-8844");

  // Reports payment-receipt picker matches shorthand PAY-7 client-side
  await page.goto("/#/reports");
  const receiptPicker = page.locator("#report-picker-payment-receipt-search");
  await expect(receiptPicker).toBeVisible();
  await receiptPicker.fill("PAY-7");
  await expect(page.locator("#report-picker-payment-receipt-results")).toContainText("PAY-000000000007");

  // Switch to Arabic (RTL) and verify shorthand COL-1 stays LTR-isolated without alias badge
  await page.goto("/#/payments");
  await page.locator("#language-toggle").click();
  await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
  await page.locator("#payment-reference-query").fill("COL-1");
  await page.locator('#payment-reference-search button[type="submit"]').click();
  await expect(page.locator('#payment-reference-result bdi[dir="ltr"]', { hasText: "COL-000000000001" })).toBeVisible();
  await expect(page.locator("#payment-reference-result .payment-reference-alias-badge")).toHaveCount(0);
  await expect(page.locator("#payment-reference-result")).toContainText("BANK-TX-8844");
});
