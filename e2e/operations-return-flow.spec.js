const { test, expect } = require("@playwright/test");
const {
  installApiBase,
  login,
  users,
  makeRunData,
  gotoRoute,
  selectOptionByText,
  ensureCoreData,
  selectOperationLineSku
} = require("./support/helpers");

test.beforeEach(async ({ page }) => {
  await installApiBase(page);
});

test("Operations return source is optional, stock disposition is per line, and settlement stays in Payments", async ({ page }) => {
  const locationId = "11111111-1111-1111-1111-111111111111";
  const subWarehouseId = "22222222-2222-2222-2222-222222222222";
  const retailLocationId = "33333333-3333-3333-3333-333333333333";
  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/api/v1/auth/refresh") {
      return json({ accessToken: "return-ui-test", user: { userId: "test-admin", username: "admin", fullName: "Admin", role: "Admin" } });
    }
    if (url.pathname === "/api/v1/inventory/locations") {
      return json([
        { id: locationId, name: "Main Warehouse", locationType: "MainWarehouse", isActive: true },
        { id: subWarehouseId, name: "Online SubWarehouse", locationType: "SubWarehouse", isActive: true },
        { id: retailLocationId, name: "Retail Counter", locationType: "Retail", isActive: true }
      ]);
    }
    if (url.pathname === "/api/v1/crm/merchants") return json({ items: [], totalCount: 0 });
    if (url.pathname === "/api/v1/operations") return json({ items: [], totalCount: 0, totalPages: 1, page: 1 });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    return json([]);
  });

  await page.goto("/en/#/operations", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#op-type")).toBeVisible();
  await expect(page.locator("#cod-charge-settings-form")).toBeVisible();
  await page.locator("#op-type").selectOption("Return");

  const sourceSale = page.locator("#op-return-source");
  await expect(sourceSale).toBeVisible();
  await expect(sourceSale).toHaveJSProperty("required", false);
  await expect(page.locator(".op-line-source-line-field").first()).toBeHidden();
  await expect(page.locator("#op-return-guidance")).toBeVisible();
  await expect(page.locator("#op-unlinked-return-guidance")).toBeVisible();
  await expect(page.locator("#op-payment")).toBeHidden();
  await expect(page.locator(".op-line-return-disposition-field").first()).toBeVisible();
  await expect(page.locator(".op-line-normal-return-qty")).toBeHidden();

  await page.locator("#op-type").selectOption("RetailSale");
  await expect(page.locator("#op-sales-channel")).toBeVisible();
  await expect(page.locator(".op-line-type option")).toHaveCount(3);
  await expect(page.locator(".op-line-type option[value='Paid']")).toHaveText(/Paid/);
  await expect(page.locator(".op-line-type option[value='Bonus']")).toHaveText(/Bonus/);
  await expect(page.locator(".op-line-type option[value='Offer']")).toHaveText(/Offer/);
  await expect(page.locator("#op-merchant")).toHaveJSProperty("required", false);
  await expect(page.locator("#op-buyer")).toBeVisible();
  await expect(page.locator("#op-buyer-phone")).toBeVisible();
  await page.locator(".op-line-type").first().selectOption("Bonus");
  await expect(page.locator(".op-line-price").first()).toHaveValue("0");
  await expect(page.locator(".op-line-price").first()).toBeDisabled();
  await page.locator(".op-line-type").first().selectOption("Offer");
  await expect(page.locator(".op-line-price").first()).toBeEnabled();
  await page.locator("#op-sales-channel").selectOption("Online");
  await expect(page.locator("#op-shipping-address")).toBeVisible();
  await expect(page.locator("#op-buyer-contact-verified")).toBeVisible();
  await expect(page.locator(".op-cod-override-field").first()).toBeVisible();
  await expect(page.locator("#op-source option")).toHaveCount(2);
  await expect(page.locator("#op-source option").nth(1)).toHaveAttribute("value", subWarehouseId);
  await page.locator("#op-online-payment").selectOption("Gateway");
  await expect(page.locator(".op-cod-override-field").first()).toBeHidden();
  await expect(page.locator("#op-online-reference")).toBeVisible();
  await expect(page.locator("#op-online-payment-verified")).toBeVisible();
  await expect(page.locator("#op-payment")).toBeVisible();
  await expect(page.locator("#op-merchant")).toHaveJSProperty("required", false);
  await expect(page.locator("#op-buyer")).toBeVisible();
  await expect(page.locator("#op-buyer-phone")).toBeVisible();

  await page.locator("#op-type").selectOption("WarehouseTransfer");
  await expect(sourceSale).toBeHidden();
  await expect(page.locator("#op-shipping-address")).toBeHidden();
});

test("merchant selection defaults sale payment and shows the return account route", async ({ page }) => {
  const merchantId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    const json = (body) => route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "merchant-route-ui-test", user: { userId: "test-admin", username: "admin", fullName: "Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/inventory/locations") return json([{ id: "11111111-1111-1111-1111-111111111111", name: "Main Warehouse", locationType: "MainWarehouse", isActive: true }]);
    if (url.pathname === "/api/v1/crm/merchants") return json({ items: [{ id: merchantId, name: "Test Merchant", status: "Active" }], totalCount: 1 });
    if (url.pathname === "/api/v1/operations") return json({ items: [], totalCount: 0, totalPages: 1, page: 1 });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    return json([]);
  });

  await page.goto("/en/#/operations", { waitUntil: "domcontentloaded" });
  await page.locator("#op-type").selectOption("RetailSale");
  const merchant = page.locator("#op-merchant");
  const payment = page.locator("#op-payment");
  await expect(merchant.locator(`option[value='${merchantId}']`)).toHaveCount(1);
  await payment.selectOption("CashHandToHand");
  await merchant.selectOption(merchantId);
  await expect(payment).toHaveValue("MerchantAccount");
  await expect(payment.locator("option[value='Wallet']")).toHaveJSProperty("hidden", true);
  await expect(payment.locator("option[value='CashHandToHand']")).toHaveJSProperty("hidden", true);
  await expect(payment.locator("option[value='BankTransfer']")).toHaveJSProperty("hidden", true);
  await merchant.selectOption("");
  await expect(payment).toHaveValue("");
  await expect(payment.locator("option[value='Wallet']")).toHaveJSProperty("hidden", false);
  await merchant.selectOption(merchantId);
  await expect(payment).toHaveValue("MerchantAccount");
  await merchant.selectOption("");
  await expect(payment).toHaveValue("");
  await expect(payment.locator("option[value='MerchantAccount']")).toHaveJSProperty("hidden", true);

  await page.locator("#op-type").selectOption("Return");
  await merchant.selectOption(merchantId);
  await expect(page.locator("#op-return-merchant-route")).toBeVisible();
  await expect(page.locator("#op-return-merchant-route")).toContainText("Merchant account");
  await expect(payment).toBeHidden();
  await page.locator("#op-type").selectOption("WholesaleSale");
  await expect(payment).toHaveValue("MerchantAccount");
  await page.locator("#op-type").selectOption("Change");
  await expect(page.locator("#op-return-merchant-route")).toBeHidden();
  await expect(payment).toHaveValue("");
  await page.locator("#op-type").selectOption("RetailSale");
  await page.locator("#op-sales-channel").selectOption("Online");
  await merchant.selectOption(merchantId);
  await expect(payment).not.toHaveValue("MerchantAccount");
});

test("linked piece Return keeps source sale lineage across same-expiry source batches", async ({ page }) => {
  const merchantId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  const productId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
  const skuId = "cccccccc-cccc-cccc-cccc-cccccccccccc";
  const sourceOperationId = "dddddddd-dddd-dddd-dddd-dddddddddddd";
  const sourceLineId = "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee";
  const batchIds = ["ffffffff-ffff-ffff-ffff-ffffffffffff", "99999999-9999-9999-9999-999999999999"];
  const locationId = "11111111-2222-3333-4444-555555555555";
  const expiryDate = "2027-06-01";
  let submitted;
  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "return-ui-test", user: { userId: merchantId, username: "admin", fullName: "Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/inventory/locations") return json([{ id: locationId, name: "Main Warehouse", locationType: "MainWarehouse", isActive: true }]);
    if (url.pathname === "/api/v1/crm/merchants") return json({ items: [{ id: merchantId, businessName: "Test Merchant", status: "Active" }], totalCount: 1, totalPages: 1, page: 1 });
    if (url.pathname === "/api/v1/operations/source-sales/" + sourceOperationId + "/lines") return json([{
      sourceOperationId, sourceOperationNumber: "OP-SOURCE-1", sourceOperationLineId: sourceLineId, skuId,
      skuCode: "RET-SKU-1", productName: "Return Product", entryMode: "Packs", originalSoldQuantity: 2,
      returnedOrExchangedQuantity: 0, remainingEligibleQuantity: 2, remainingEligiblePhysicalPieces: 6,
      lotNumber: null, expiryDate, sourceBatches: batchIds.map((sourceBatchId, index) => ({ sourceBatchId, lotNumber: `LOT-${index + 1}`, expiryDate, openedPieceLots: [] }))
    }]);
    if (url.pathname === "/api/v1/operations" && route.request().method() === "POST") {
      submitted = route.request().postDataJSON();
      return json({ id: "22222222-3333-4444-5555-666666666666", operationNumber: "OP-RETURN-1", status: "Draft" }, 201);
    }
    if (url.pathname === "/api/v1/operations") return json({ items: [{ id: sourceOperationId, operationNumber: "OP-SOURCE-1", operationType: "WholesaleSale", status: "Completed", clientId: merchantId, createdAt: "2026-01-01T00:00:00Z" }], totalCount: 1, totalPages: 1, page: 1 });
    if (url.pathname === "/api/v1/catalog/products") return json({ items: [{ id: productId, name: "Return Product", brandName: "Test", piecesPerPack: 3 }], totalCount: 1, totalPages: 1, page: 1 });
    if (url.pathname === "/api/v1/catalog/skus") return json({ items: [{ id: skuId, productId, skuCode: "RET-SKU-1", productName: "Return Product", colorName: "Blue", size: "-1.00", isActive: true }], totalCount: 1, totalPages: 1, page: 1 });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    return json({ items: [], totalCount: 0, totalPages: 1, page: 1 });
  });

  await page.goto("/en/#/operations", { waitUntil: "domcontentloaded" });
  await page.locator("#op-type").selectOption("Return");
  await page.locator("#op-source").selectOption(locationId);
  await page.locator("#op-merchant").selectOption(merchantId);
  await expect(page.locator("#op-return-source option").filter({ hasText: "OP-SOURCE-1" })).toHaveCount(1);
  await page.locator("#op-return-source").selectOption(sourceOperationId);
  const row = page.locator(".line-editor-row").first();
  await selectOperationLineSku(row, "RET-SKU-1");
  const sourceLineSelect = row.locator(".op-line-source-line");
  await expect(sourceLineSelect).toHaveJSProperty("required", true);
  await sourceLineSelect.selectOption(sourceLineId);
  await row.locator(".op-line-entry-mode").selectOption("Pieces");
  await expect(row.locator(".op-line-stock-option option").nth(1)).toContainText("6 pieces");
  await row.locator(".op-line-stock-option").selectOption({ index: 1 });
  await row.locator(".op-line-qty").fill("6");
  const [response] = await Promise.all([
    page.waitForResponse((value) => value.url().split("?")[0].endsWith("/api/v1/operations") && value.request().method() === "POST"),
    page.locator("#operation-submit-button").click()
  ]);
  expect(response.status()).toBe(201);
  expect(submitted.returnReferenceOperationId).toBe(sourceOperationId);
  expect(submitted.lines[0]).toMatchObject({
    skuId, entryMode: "Pieces", pieceQuantity: 6, expiryDate,
    sourceOperationId, sourceOperationLineId: sourceLineId, sourceBatchId: null, sourceOpenedPieceLotId: null
  });
});

test("unlinked Return accepts an expiry absent from warehouse stock", async ({ page }) => {
  const merchantId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  const productId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
  const skuId = "cccccccc-cccc-cccc-cccc-cccccccccccc";
  const sourceOperationId = "dddddddd-dddd-dddd-dddd-dddddddddddd";
  const sourceLineId = "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee";
  const batchIds = ["ffffffff-ffff-ffff-ffff-ffffffffffff", "99999999-9999-9999-9999-999999999999"];
  const locationId = "11111111-2222-3333-4444-555555555555";
  const expiryDate = "2027-06-01";
  let submitted;
  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "return-ui-test", user: { userId: merchantId, username: "admin", fullName: "Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/inventory/locations") return json([{ id: locationId, name: "Main Warehouse", locationType: "MainWarehouse", isActive: true }]);
    if (url.pathname === "/api/v1/crm/merchants") return json({ items: [{ id: merchantId, businessName: "Test Merchant", status: "Active" }], totalCount: 1, totalPages: 1, page: 1 });
    if (url.pathname === "/api/v1/operations/source-sales/" + sourceOperationId + "/lines") return json([{
      sourceOperationId, sourceOperationNumber: "OP-SOURCE-1", sourceOperationLineId: sourceLineId, skuId,
      skuCode: "RET-SKU-1", productName: "Return Product", entryMode: "Packs", originalSoldQuantity: 2,
      returnedOrExchangedQuantity: 0, remainingEligibleQuantity: 2, remainingEligiblePhysicalPieces: 6,
      lotNumber: null, expiryDate, sourceBatches: batchIds.map((sourceBatchId, index) => ({ sourceBatchId, lotNumber: `LOT-${index + 1}`, expiryDate, openedPieceLots: [] }))
    }]);
    if (url.pathname === "/api/v1/operations" && route.request().method() === "POST") {
      submitted = route.request().postDataJSON();
      return json({ id: "22222222-3333-4444-5555-666666666666", operationNumber: "OP-RETURN-1", status: "Draft" }, 201);
    }
    if (url.pathname === "/api/v1/operations") return json({ items: [{ id: sourceOperationId, operationNumber: "OP-SOURCE-1", operationType: "WholesaleSale", status: "Completed", clientId: merchantId, createdAt: "2026-01-01T00:00:00Z" }], totalCount: 1, totalPages: 1, page: 1 });
    if (url.pathname === "/api/v1/catalog/products") return json({ items: [{ id: productId, name: "Return Product", brandName: "Test", piecesPerPack: 3 }], totalCount: 1, totalPages: 1, page: 1 });
    if (url.pathname === "/api/v1/catalog/skus") return json({ items: [{ id: skuId, productId, skuCode: "RET-SKU-1", productName: "Return Product", colorName: "Blue", size: "-1.00", isActive: true }], totalCount: 1, totalPages: 1, page: 1 });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    return json({ items: [], totalCount: 0, totalPages: 1, page: 1 });
  });

  await page.goto("/en/#/operations", { waitUntil: "domcontentloaded" });
  await page.locator("#op-type").selectOption("Return");
  await page.locator("#op-source").selectOption(locationId);
  await page.locator("#op-merchant").selectOption(merchantId);
  const row = page.locator(".line-editor-row").first();
  await selectOperationLineSku(row, "RET-SKU-1");
  await row.locator(".op-line-entry-mode").selectOption("Pieces");
  const expiry = row.locator(".op-line-expiry");
  await expect(expiry).toBeVisible();
  await expiry.fill(expiryDate);
  await expect(expiry).toHaveValue(expiryDate);
  await row.locator(".op-line-qty").fill("6");
  const [response] = await Promise.all([
    page.waitForResponse((value) => value.url().split("?")[0].endsWith("/api/v1/operations") && value.request().method() === "POST"),
    page.locator("#operation-submit-button").click()
  ]);
  expect(response.status()).toBe(201);
  expect(submitted.returnReferenceOperationId).toBeNull();
  expect(submitted.lines[0]).toMatchObject({
    skuId, entryMode: "Pieces", pieceQuantity: 6, expiryDate,
    sourceOperationId: null, sourceOperationLineId: null, sourceBatchId: null, sourceOpenedPieceLotId: null
  });
});

test("Return entitlement settlement is requested from Payments and keeps exception value held", async ({ page }) => {
  const entitlementId = "55555555-5555-5555-5555-555555555555";
  const settlementRequests = [];
  let settlementCreated = false;
  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "return-ui-test", user: { userId: "test-admin", username: "admin", fullName: "Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/crm/merchants") return json({ items: [], totalCount: 0 });
    if (url.pathname === "/api/v1/users") return json([]);
    if (url.pathname === "/api/v1/payments/finance-account-options") return json([{ id: "66666666-6666-6666-6666-666666666666", name: "Cash Drawer", type: "CashOnHand" }]);
    if (url.pathname === "/api/v1/payments/return-entitlements") return json([{
      id: entitlementId, returnOperationId: "77777777-7777-7777-7777-777777777777",
      originalSaleOperationId: "88888888-8888-8888-8888-888888888888", beneficiaryKind: "Anonymous",
      buyerName: "Walk-in buyer", paymentTrack: "Retail", normalAmount: 10, exceptionAmount: 5,
      sourcePayableAmount: 10, accountLevelPayableAmount: 0, unvaluedExceptionAmount: 5,
      settleableAmount: 10, exceptionHeldAmount: 5, settledAmount: 0, reservedAmount: settlementCreated ? 10 : 0,
      status: settlementCreated ? "Reserved" : "Held", originalPaymentStatus: "Completed"
    }]);
    if (url.pathname === `/api/v1/payments/return-entitlements/${entitlementId}/settlements` && route.request().method() === "POST") {
      settlementRequests.push(route.request().postDataJSON());
      settlementCreated = true;
      return json({ returnEntitlementId: entitlementId, entitlementStatus: "Reserved", reservedAmount: 10, settledAmount: 0, cashRecordId: "99999999-9999-9999-9999-999999999999", settlementStatus: "PendingAdminReview" }, 201);
    }
    return json({ items: [], totalCount: 0, totalPages: 1, page: 1 });
  });

  await page.goto("/en/#/payments", { waitUntil: "domcontentloaded" });
  await page.locator('[data-payment-view="review"]').click();
  const row = page.locator(`#return-entitlement-rows tr[data-return-entitlement-id="${entitlementId}"]`);
  await expect(row).toBeVisible();
  await expect(row).toContainText(/held until finance records a valuation/i);
  await expect(row.locator("td").nth(4)).toContainText("10.00");
  await row.getByRole("button", { name: /settle return entitlement/i }).click();
  await expect(page.locator(".return-settlement-dialog")).toBeVisible();
  await expect(page.locator("#return-settlement-scope")).toHaveJSProperty("required", true);
  await expect(page.locator("#return-settlement-scope")).toHaveValue("SourceOperation");
  await expect(page.locator("#return-settlement-method option[value='NoSettlement']")).toHaveCount(0);
  await page.locator("#return-settlement-scope").selectOption("SourceOperation");
  await expect(page.locator("#return-settlement-amount")).toHaveAttribute("max", "10");
  await expect(page.locator("#return-settlement-math")).toContainText(/customer refund/i);
  await expect(page.locator("#return-settlement-finance-account option")).toHaveCount(2);
  await page.locator("#return-settlement-method").selectOption("CashHandToHand");
  await page.locator("#return-settlement-amount").fill("10");
  await page.locator("#return-settlement-finance-account").selectOption("66666666-6666-6666-6666-666666666666");
  await page.locator("#return-settlement-notes").fill("Physical goods received; excess amount held for review.");
  await page.locator(".return-settlement-dialog [type='submit']").click();
  await expect.poll(() => settlementRequests.length).toBe(1);
  expect(settlementRequests[0]).toMatchObject({
    amount: 10,
    settlementMethod: "CashHandToHand",
    settlementScope: "SourceOperation",
    financeAccountId: "66666666-6666-6666-6666-666666666666",
    transferFeeAmount: null,
    notes: "Physical goods received; excess amount held for review."
  });
  await expect(page.locator("#notification-area")).toContainText(/return settlement request submitted for review/i);
  await expect(row).toContainText(/reserved/i);
  await expect(row).toContainText(/held until finance records a valuation/i);
});

test("Merchant CashRefund settlement asks for its Finance account", async ({ page }) => {
  const entitlementId = "55555555-5555-5555-5555-555555555556";
  const settlementRequests = [];
  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "return-ui-test", user: { userId: "test-admin", username: "admin", fullName: "Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/crm/merchants") return json({ items: [], totalCount: 0 });
    if (url.pathname === "/api/v1/users") return json([]);
    if (url.pathname === "/api/v1/payments/finance-account-options") return json([{ id: "cccccccc-cccc-cccc-cccc-cccccccccccc", name: "Cash Drawer", type: "CashOnHand" }]);
    if (url.pathname === "/api/v1/payments/return-entitlements") return json([{
      id: entitlementId, returnOperationId: "77777777-7777-7777-7777-777777777778",
      originalSaleOperationId: "88888888-8888-8888-8888-888888888889", merchantId: "99999999-9999-9999-9999-999999999999",
      merchantName: "Test Merchant", beneficiaryKind: "Merchant", sourceAvailable: 0, valuationAvailable: 30,
      unvaluedHeld: 0, reservedAmount: 0, settledAmount: 0, waivedAmount: 0, status: "Held"
    }]);
    if (url.pathname === `/api/v1/payments/return-entitlements/${entitlementId}/settlements` && route.request().method() === "POST") {
      settlementRequests.push(route.request().postDataJSON());
      return json({ returnEntitlementId: entitlementId, entitlementStatus: "Reserved", reservedAmount: 30, settledAmount: 0, financialAdjustmentId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", settlementStatus: "PendingAdminReview" }, 201);
    }
    return json({ items: [], totalCount: 0, totalPages: 1, page: 1 });
  });

  await page.goto("/en/#/payments", { waitUntil: "domcontentloaded" });
  await page.locator('[data-payment-view="review"]').click();
  const row = page.locator(`#return-entitlement-rows tr[data-return-entitlement-id="${entitlementId}"]`);
  await expect(row).toBeVisible();
  await row.getByRole("button", { name: /settle return entitlement/i }).click();
  await expect(page.locator("#return-settlement-scope option[value='MerchantAccount']")).toHaveCount(1);
  await page.locator("#return-settlement-scope").selectOption("MerchantAccount");
  await page.locator("#return-settlement-method").selectOption("CashRefund");
  await expect(page.locator(".return-settlement-finance-account-field")).toBeVisible();
  await page.locator("#return-settlement-amount").fill("30");
  await page.locator("#return-settlement-finance-account").selectOption("cccccccc-cccc-cccc-cccc-cccccccccccc");
  await page.locator(".return-settlement-dialog [type='submit']").click();
  await expect.poll(() => settlementRequests.length).toBe(1);
  expect(settlementRequests[0]).toMatchObject({ amount: 30, settlementMethod: "CashRefund", settlementScope: "MerchantAccount", financeAccountId: "cccccccc-cccc-cccc-cccc-cccccccccccc" });
});

test("Return entitlement holds unvalued funds and exposes only actions supported by the current workspace", async ({ page }) => {
  const entitlementId = "55555555-5555-5555-5555-555555555557";
  let role = "Accountant";
  let userId = "accountant-requester";
  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "return-ui-test", user: { userId, username: role.toLowerCase(), fullName: role, role } });
    if (url.pathname === "/api/v1/crm/merchants") return json({ items: [], totalCount: 0 });
    if (url.pathname === "/api/v1/users") return json([]);
    if (url.pathname === "/api/v1/payments/finance-account-options") return json([]);
    if (url.pathname === "/api/v1/payments/return-entitlements") return json([{
      id: entitlementId, returnOperationId: "77777777-7777-7777-7777-777777777779",
      originalSaleOperationId: "88888888-8888-8888-8888-888888888890", beneficiaryKind: "Anonymous",
      sourceAvailable: 0, valuationAvailable: 0, unvaluedHeld: 4, reservedAmount: 0, settledAmount: 0,
      waivedAmount: 0, status: "Held"
    }]);
    return json({ items: [], totalCount: 0, totalPages: 1, page: 1 });
  });

  await page.goto("/en/#/payments", { waitUntil: "domcontentloaded" });
  await page.locator('[data-payment-view="review"]').click();
  const row = page.locator(`#return-entitlement-rows tr[data-return-entitlement-id="${entitlementId}"]`);
  await expect(row).toBeVisible();
  await expect(row).toContainText(/held until finance records a valuation/i);
  await expect(row.getByRole("button", { name: /settle return entitlement/i })).toHaveCount(0);
  await expect(row.getByRole("button", { name: /waiver/i })).toHaveCount(0);

  role = "Admin";
  userId = "admin-reviewer";
  await page.reload({ waitUntil: "domcontentloaded" });
  await page.locator('[data-payment-view="review"]').click();
  const reviewedRow = page.locator(`#return-entitlement-rows tr[data-return-entitlement-id="${entitlementId}"]`);
  await expect(reviewedRow).toContainText(/held until finance records a valuation/i);
  await expect(reviewedRow.getByRole("button", { name: /settle return entitlement|waiver/i })).toHaveCount(0);
});

test("Return approval submission requires a reason", async ({ page }) => {
  const operationId = "44444444-4444-4444-4444-444444444444";
  const submittedBodies = [];
  let confirmAttempts = 0;
  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "return-ui-test", user: { userId: "test-admin", username: "admin", fullName: "Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/inventory/locations") return json([{ id: "11111111-1111-1111-1111-111111111111", name: "Main Warehouse", locationType: "MainWarehouse", isActive: true }]);
    if (url.pathname === "/api/v1/operations" && route.request().method() === "GET") return json({ items: [{ id: operationId, operationNumber: "RET-TEST", operationType: "Return", status: "Draft", sourceLocationName: "Main Warehouse", createdAt: new Date().toISOString(), workflow: { status: "Draft", actions: [{ key: "submit-approval", requiresReason: true }] } }], totalCount: 1, totalPages: 1, page: 1 });
    if (url.pathname === `/api/v1/operations/${operationId}/submit-approval`) {
      submittedBodies.push(route.request().postDataJSON());
      confirmAttempts += 1;
      return json({ operationId, status: "PendingApproval" });
    }
    if (url.pathname === "/api/v1/crm/merchants") return json({ items: [], totalCount: 0 });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    return json([]);
  });

  await page.goto("/en/#/operations", { waitUntil: "domcontentloaded" });
  const action = page.locator(`[data-op-id="${operationId}"][data-op-action="submit-approval"]`);
  await expect(action).toBeVisible();
  await action.click();
  await page.locator("[data-dialog-confirm]").click();
  await expect(page.locator(".dialog-input")).toBeVisible();
  await page.locator(".dialog-input").fill("Batch mismatch inspected and submitted for review.");
  await page.locator(".dialog-card [type='submit']").click();
  await expect.poll(() => confirmAttempts).toBe(1);
  expect(submittedBodies[0]).toMatchObject({ reason: "Batch mismatch inspected and submitted for review." });
});

test("Operations return editor allows an unlinked merchant or retail return", async ({ page }) => {
  const data = makeRunData("RETURN-UI");
  const e2eApi = process.env.LENSEE_E2E_API_URL || "http://127.0.0.1:55000";
  await page.route(/\/api\//, async (route) => {
    const source = new URL(route.request().url());
    const response = await route.fetch({ url: `${e2eApi}${source.pathname}${source.search}` });
    await route.fulfill({ response });
  });
  await page.route("**/health", async (route) => {
    const response = await route.fetch({ url: `${e2eApi}/health` });
    await route.fulfill({ response });
  });
  await login(page, users.admin);
  await ensureCoreData(page, data);
  await gotoRoute(page, "/operations");

  await page.locator("#op-type").selectOption("Return");
  const sourceSale = page.locator("#op-return-source");
  await expect(sourceSale).toBeVisible();
  await expect(sourceSale).toHaveJSProperty("required", false);
  await expect(page.locator(".op-line-source-line-field").first()).toBeHidden();
  await expect(page.locator("#op-buyer")).toBeVisible();

  await selectOptionByText(page.locator("#op-merchant"), data.merchant);
  await expect(sourceSale).toHaveJSProperty("required", false);
  await selectOptionByText(page.locator("#op-source"), /Roxy|Main/i);
  const row = page.locator(".line-editor-row").first();
  await selectOperationLineSku(row, data.product);
  await expect(row.locator(".op-line-source-line-field")).toBeHidden();
  await expect(row.locator(".op-line-stock-option")).toBeVisible();

  await page.locator("#op-merchant").selectOption("");
  await expect(sourceSale).toHaveJSProperty("required", false);
  await expect(row.locator(".op-line-source-line-field")).toBeHidden();
});

test("Operations records initial payment method without choosing a Finance receiving account", async ({ page }) => {
  const data = makeRunData("OP-ACCOUNT-UI");
  const e2eApi = process.env.LENSEE_E2E_API_URL || "http://127.0.0.1:55000";
  await page.route(/\/api\//, async (route) => {
    const source = new URL(route.request().url());
    const response = await route.fetch({ url: `${e2eApi}${source.pathname}${source.search}` });
    await route.fulfill({ response });
  });
  await page.route("**/health", async (route) => {
    const response = await route.fetch({ url: `${e2eApi}/health` });
    await route.fulfill({ response });
  });
  await login(page, users.admin);
  await ensureCoreData(page, data);
  await gotoRoute(page, "/operations");

  await page.locator("#op-type").selectOption("RetailSale");
  const payment = page.locator("#op-payment");
  await expect(page.locator("#op-finance-account")).toHaveCount(0);
  await expect(payment.locator("option[value='BankTransfer']")).toHaveCount(1);
  await expect(payment.locator("option[value='MerchantAccount']")).toHaveJSProperty("hidden", true);
  await selectOptionByText(page.locator("#op-merchant"), data.merchant);
  await expect(payment.locator("option[value='MerchantAccount']")).toHaveJSProperty("hidden", false);
  await expect(payment).toHaveValue("MerchantAccount");
  await expect(payment.locator("option[value='Wallet']")).toHaveJSProperty("hidden", true);
  await expect(page.locator("#op-finance-account")).toHaveCount(0);
});

test("Operations line editor preserves 31/08/2027 expiry selection across Add line, price edits, Remove line, and draft edit for all operation types", async ({ page }) => {
  const mainWarehouseId = "11111111-1111-1111-1111-111111111111";
  const subWarehouseId = "22222222-2222-2222-2222-222222222222";
  const merchantId = "33333333-3333-3333-3333-333333333333";
  const productId = "44444444-4444-4444-4444-444444444444";
  const skuAId = "55555555-5555-5555-5555-555555555555";
  const skuBId = "66666666-6666-6666-6666-666666666666";
  const sourceOperationId = "77777777-7777-7777-7777-777777777777";
  const sourceLineId = "88888888-8888-8888-8888-888888888888";
  const sourceBatchId = "99999999-9999-9999-9999-999999999999";
  const savedReturnDraftId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
  const targetIsoExpiry = "2027-08-31";
  const targetDisplayExpiry = "31/08/2027";
  const secondaryIsoExpiry = "2028-03-15";
  const secondaryDisplayExpiry = "15/03/2028";
  const submittedPayloads = [];

  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });

    if (url.pathname === "/api/v1/auth/refresh") {
      return json({ accessToken: "expiry-all-ops-test", user: { userId: "test-admin", username: "admin", fullName: "Admin", role: "Admin" } });
    }
    if (url.pathname === "/api/v1/inventory/locations") {
      return json([
        { id: mainWarehouseId, name: "Main Warehouse", locationType: "MainWarehouse", isActive: true },
        { id: subWarehouseId, name: "Branch SubWarehouse", locationType: "SubWarehouse", isActive: true }
      ]);
    }
    if (url.pathname === "/api/v1/crm/merchants") {
      await delay(30);
      return json({ items: [{ id: merchantId, businessName: "Optic Partner", status: "Active" }], totalCount: 1, totalPages: 1, page: 1 });
    }
    if (url.pathname === "/api/v1/catalog/products") {
      await delay(25);
      return json({
        items: [{ id: productId, name: "Daily Lens", brandName: "Lensee", categoryName: "Lenses", productType: "ContactLens", piecesPerPack: 2, sellMode: "PackOrPieces" }],
        totalCount: 1, totalPages: 1, page: 1
      });
    }
    if (url.pathname === "/api/v1/catalog/skus") {
      const search = (url.searchParams.get("search") || "").toUpperCase();
      const allSkus = [
        { id: skuAId, productId, skuCode: "EXP-SKU-A", productName: "Daily Lens", brandName: "Lensee", powerSign: "-", powerValue: 1.0, colorName: "Blue", size: "2 Pack", piecesPerPack: 2, sellMode: "PackOrPieces", isActive: true },
        { id: skuBId, productId, skuCode: "EXP-SKU-B", productName: "Daily Lens", brandName: "Lensee", powerSign: "-", powerValue: 2.0, colorName: "Green", size: "2 Pack", piecesPerPack: 2, sellMode: "PackOrPieces", isActive: true }
      ];
      const filtered = search ? allSkus.filter((sku) => sku.skuCode.includes(search)) : allSkus;
      return json({ items: filtered, totalCount: filtered.length, totalPages: 1, page: 1 });
    }
    if (url.pathname === `/api/v1/catalog/skus/${skuAId}`) {
      return json({ id: skuAId, productId, skuCode: "EXP-SKU-A", productName: "Daily Lens", brandName: "Lensee", powerSign: "-", powerValue: 1.0, colorName: "Blue", size: "2 Pack", piecesPerPack: 2, sellMode: "PackOrPieces", isActive: true });
    }
    if (url.pathname === "/api/v1/inventory/available-sku-ids") {
      await delay(40);
      return json([skuAId, skuBId]);
    }
    if (url.pathname === "/api/v1/inventory/batches") {
      await delay(45);
      return json({
        items: [
          { id: "b1111111-1111-1111-1111-111111111111", lotNumber: "LOT-2708", expiryDate: targetIsoExpiry, packQuantity: 10, pieceQuantity: 20, loosePieceQuantity: 0 },
          { id: "b2222222-2222-2222-2222-222222222222", lotNumber: "LOT-2803", expiryDate: secondaryIsoExpiry, packQuantity: 8, pieceQuantity: 16, loosePieceQuantity: 0 }
        ],
        totalCount: 2, totalPages: 1, page: 1
      });
    }
    if (url.pathname === "/api/v1/inventory/stock-options") {
      await delay(45);
      return json([
        { locationId: mainWarehouseId, skuId: url.searchParams.get("skuId"), lotNumber: "LOT-2708", expiryDate: targetIsoExpiry, packQuantity: 10, pieceQuantity: 20, loosePieceQuantity: 1 },
        { locationId: mainWarehouseId, skuId: url.searchParams.get("skuId"), lotNumber: "LOT-2803", expiryDate: secondaryIsoExpiry, packQuantity: 8, pieceQuantity: 16, loosePieceQuantity: 0 }
      ]);
    }
    if (url.pathname === `/api/v1/operations/source-sales/${sourceOperationId}/lines`) {
      await delay(35);
      return json([{
        sourceOperationId,
        sourceOperationNumber: "OP-SALE-100",
        sourceOperationLineId: sourceLineId,
        skuId: skuAId,
        skuCode: "EXP-SKU-A",
        productName: "Daily Lens",
        entryMode: "Packs",
        originalSoldQuantity: 4,
        returnedOrExchangedQuantity: 0,
        remainingEligibleQuantity: 4,
        remainingEligiblePhysicalPieces: 8,
        lotNumber: "LOT-2708",
        expiryDate: targetIsoExpiry,
        sourceBatches: [{ sourceBatchId, lotNumber: "LOT-2708", expiryDate: targetIsoExpiry, openedPieceLots: [] }]
      }]);
    }
    if (url.pathname === `/api/v1/operations/${savedReturnDraftId}/editor`) {
      return json({
        id: savedReturnDraftId,
        operationNumber: "OP-RET-DRAFT",
        operationType: "Return",
        status: "Draft",
        concurrencyVersion: 1,
        sourceLocationId: mainWarehouseId,
        clientId: merchantId,
        clientName: "Optic Partner",
        returnReferenceOperationId: sourceOperationId,
        lines: [{
          id: "cccccccc-dddd-eeee-ffff-111111111111",
          skuId: skuAId,
          skuCode: "EXP-SKU-A",
          productName: "Daily Lens",
          entryMode: "Packs",
          quantity: 1,
          packQuantity: 1,
          unitPrice: 75,
          expiryDate: targetIsoExpiry,
          returnDisposition: "Sellable",
          sourceOperationId,
          sourceOperationLineId: sourceLineId,
          sourceBatchId
        }]
      });
    }
    if (url.pathname === "/api/v1/operations" && route.request().method() === "POST") {
      const payload = route.request().postDataJSON();
      submittedPayloads.push(payload);
      return json({ id: `dddddddd-0000-0000-0000-${String(submittedPayloads.length).padStart(12, "0")}`, operationNumber: `OP-NEW-${submittedPayloads.length}`, status: "Draft" }, 201);
    }
    if (url.pathname === "/api/v1/operations") {
      return json({
        items: [
          {
            id: sourceOperationId,
            operationNumber: "OP-SALE-100",
            operationType: "WholesaleSale",
            status: "Completed",
            clientId: merchantId,
            createdAt: "2026-10-01T10:00:00Z",
            workflow: { actions: [] }
          },
          {
            id: savedReturnDraftId,
            operationNumber: "OP-RET-DRAFT",
            operationType: "Return",
            status: "Draft",
            clientId: merchantId,
            createdAt: "2026-10-02T10:00:00Z",
            workflow: { actions: [{ key: "edit-draft" }] }
          }
        ],
        totalCount: 2, totalPages: 1, page: 1
      });
    }
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    return json([]);
  });

  const selectStockExpiry = async (row, isoExpiry) => {
    const select = row.locator(".op-line-stock-option");
    await expect.poll(async () => select.locator("option").evaluateAll((options, expected) =>
      options.some((opt) => {
        if (!opt.value) return false;
        try { return JSON.parse(decodeURIComponent(opt.value)).expiryDate === expected; } catch { return false; }
      }), isoExpiry)).toBe(true);
    const encoded = encodeURIComponent(JSON.stringify({ expiryDate: isoExpiry }));
    await select.selectOption(encoded);
  };

  const expectRowExpiryPreserved = async (row, displayExpiry, isoExpiry, usesBatchSelect = true) => {
    await expect(row.locator(".op-line-expiry")).toHaveValue(displayExpiry);
    if (usesBatchSelect) {
      const encoded = encodeURIComponent(JSON.stringify({ expiryDate: isoExpiry }));
      await expect(row.locator(".op-line-stock-option")).toHaveValue(encoded);
    }
  };

  await page.goto("/en/#/operations", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#op-type")).toBeVisible();

  const scenarios = [
    {
      type: "Return",
      usesBatchSelect: true,
      setupHeader: async () => {
        await page.locator("#op-source").selectOption(mainWarehouseId);
        await expect(page.locator("#op-merchant option[value='" + merchantId + "']")).toHaveCount(1);
        await page.locator("#op-merchant").selectOption(merchantId);
      },
      editFirstRowExtra: async (row) => {
        await row.locator(".op-line-price").fill("55");
        await row.locator(".op-line-price").dispatchEvent("change");
      }
    },
    {
      type: "Change",
      usesBatchSelect: true,
      secondSection: "ChangeIn",
      setupHeader: async () => {
        await page.locator("#op-source").selectOption(mainWarehouseId);
        await expect(page.locator("#op-merchant option[value='" + merchantId + "']")).toHaveCount(1);
        await page.locator("#op-merchant").selectOption(merchantId);
        await page.locator("#op-payment").selectOption("CashHandToHand");
      },
      editFirstRowExtra: async (row) => {
        await row.locator(".op-line-price").fill("80");
        await row.locator(".op-line-price").dispatchEvent("change");
      }
    },
    {
      type: "InventoryReceipt",
      usesBatchSelect: false,
      setupHeader: async () => {
        await page.locator("#op-destination").selectOption(mainWarehouseId);
        await page.locator("#op-supplier").fill("Factory Supplier");
      }
    },
    {
      type: "WarehouseTransfer",
      usesBatchSelect: true,
      setupHeader: async () => {
        await page.locator("#op-source").selectOption(mainWarehouseId);
        await page.locator("#op-destination").selectOption(subWarehouseId);
      }
    },
    {
      type: "WholesaleSale",
      usesBatchSelect: true,
      setupHeader: async () => {
        await page.locator("#op-source").selectOption(mainWarehouseId);
        await expect(page.locator("#op-merchant option[value='" + merchantId + "']")).toHaveCount(1);
        await page.locator("#op-merchant").selectOption(merchantId);
        await page.locator("#op-payment").selectOption("MerchantAccount");
      },
      editFirstRowExtra: async (row) => {
        await row.locator(".op-line-price").fill("120");
        await row.locator(".op-line-price").dispatchEvent("change");
      }
    },
    {
      type: "RetailSale",
      usesBatchSelect: true,
      setupHeader: async () => {
        await page.locator("#op-source").selectOption(subWarehouseId);
        await page.locator("#op-buyer").fill("Walk-in Customer");
        await page.locator("#op-payment").selectOption("CashHandToHand");
      },
      editFirstRowExtra: async (row) => {
        await row.locator(".op-line-price").fill("140");
        await row.locator(".op-line-price").dispatchEvent("change");
      }
    },
    {
      type: "WriteOff",
      usesBatchSelect: true,
      setupHeader: async () => {
        await page.locator("#op-source").selectOption(mainWarehouseId);
      }
    }
  ];

  for (const scenario of scenarios) {
    await page.locator("#operation-editor-reset").click();
    await page.locator("#op-type").selectOption(scenario.type);
    await scenario.setupHeader();

    const firstRow = page.locator("#op-lines .line-editor-row").first();
    await selectOperationLineSku(firstRow, "EXP-SKU-A");
    if (scenario.usesBatchSelect) {
      await selectStockExpiry(firstRow, targetIsoExpiry);
    } else {
      await firstRow.locator(".op-line-expiry").fill(targetDisplayExpiry);
      await firstRow.locator(".op-line-expiry").dispatchEvent("change");
    }
    if (scenario.editFirstRowExtra) {
      await scenario.editFirstRowExtra(firstRow);
    }
    await expectRowExpiryPreserved(firstRow, targetDisplayExpiry, targetIsoExpiry, scenario.usesBatchSelect);

    // Click Add line and verify Line 1 retains 31/08/2027 immediately and after async batch refresh settles
    await page.locator("#op-add-line").click();
    await expect(page.locator("#op-lines .line-editor-row")).toHaveCount(2);
    const rebuiltFirstRow = page.locator("#op-lines .line-editor-row").nth(0);
    const secondRow = page.locator("#op-lines .line-editor-row").nth(1);
    await expectRowExpiryPreserved(rebuiltFirstRow, targetDisplayExpiry, targetIsoExpiry, scenario.usesBatchSelect);

    // Configure Line 2 (including ChangeIn section switch for Change) and confirm Line 1 still retains 31/08/2027
    if (scenario.secondSection) {
      await secondRow.locator(".op-line-section").selectOption(scenario.secondSection);
    }
    await selectOperationLineSku(secondRow, "EXP-SKU-B");
    if (scenario.usesBatchSelect) {
      await selectStockExpiry(secondRow, secondaryIsoExpiry);
    } else {
      await secondRow.locator(".op-line-expiry").fill(secondaryDisplayExpiry);
      await secondRow.locator(".op-line-expiry").dispatchEvent("change");
    }
    if (["WholesaleSale", "RetailSale", "Change"].includes(scenario.type)) {
      await secondRow.locator(".op-line-price").fill("95");
      await secondRow.locator(".op-line-price").dispatchEvent("change");
    }

    // Add a 3rd line, then remove it (testing Remove line row rebuild too) unless Change requires 2 sides
    await page.locator("#op-add-line").click();
    await expect(page.locator("#op-lines .line-editor-row")).toHaveCount(3);
    await expectRowExpiryPreserved(page.locator("#op-lines .line-editor-row").nth(0), targetDisplayExpiry, targetIsoExpiry, scenario.usesBatchSelect);
    await expectRowExpiryPreserved(page.locator("#op-lines .line-editor-row").nth(1), secondaryDisplayExpiry, secondaryIsoExpiry, scenario.usesBatchSelect);
    await page.locator("#op-lines .line-editor-row").nth(2).locator(".op-remove-line").click();
    await expect(page.locator("#op-lines .line-editor-row")).toHaveCount(2);
    await expectRowExpiryPreserved(page.locator("#op-lines .line-editor-row").nth(0), targetDisplayExpiry, targetIsoExpiry, scenario.usesBatchSelect);
    await expectRowExpiryPreserved(page.locator("#op-lines .line-editor-row").nth(1), secondaryDisplayExpiry, secondaryIsoExpiry, scenario.usesBatchSelect);

    const countBefore = submittedPayloads.length;
    await page.locator("#operation-submit-button").click();
    await expect.poll(() => submittedPayloads.length).toBe(countBefore + 1);
    const savedPayload = submittedPayloads[submittedPayloads.length - 1];
    expect(savedPayload.operationType).toBe(scenario.type);
    expect(savedPayload.lines).toHaveLength(2);
    expect(savedPayload.lines[0].expiryDate).toBe(targetIsoExpiry);
    expect(savedPayload.lines[1].expiryDate).toBe(secondaryIsoExpiry);
  }

  // Also verify loading a persisted sale-linked Return draft via Edit preserves 31/08/2027 and lineage across Add line
  await page.locator(`[data-op-edit="${savedReturnDraftId}"]`).click();
  await expect(page.locator("#op-return-source")).toHaveValue(sourceOperationId);
  const editedFirstRow = page.locator("#op-lines .line-editor-row").first();
  await expect(editedFirstRow.locator(".op-line-source-line")).toHaveValue(sourceLineId);
  await expectRowExpiryPreserved(editedFirstRow, targetDisplayExpiry, targetIsoExpiry, true);
  await page.locator("#op-add-line").click();
  await expect(page.locator("#op-lines .line-editor-row")).toHaveCount(2);
  await expect(page.locator("#op-lines .line-editor-row").first().locator(".op-line-source-line")).toHaveValue(sourceLineId);
  await expectRowExpiryPreserved(page.locator("#op-lines .line-editor-row").first(), targetDisplayExpiry, targetIsoExpiry, true);
});

test("Return line shows merchant product-level eligibility shared across SKUs and expiries, and flags excess", async ({ page }) => {
  const merchantId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  const productId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
  const skuA = "cccccccc-cccc-cccc-cccc-cccccccccccc";
  const skuB = "dddddddd-dddd-dddd-dddd-dddddddddddd";
  const locationId = "11111111-2222-3333-4444-555555555555";
  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "t", user: { userId: "u", username: "admin", fullName: "Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/inventory/locations") return json([{ id: locationId, name: "Main Warehouse", locationType: "MainWarehouse", isActive: true }]);
    if (url.pathname === "/api/v1/crm/merchants") return json({ items: [{ id: merchantId, businessName: "Test Merchant", status: "Active" }], totalCount: 1, totalPages: 1, page: 1 });
    if (url.pathname === `/api/v1/crm/merchants/${merchantId}/batch-history`) return json([
      { skuId: skuA, productId, skuCode: "ELG-A", productName: "Elig Product", expiryDate: "2028-12-31", soldPhysicalPieces: 60, returnedPhysicalPieces: 25, remainingPhysicalPieces: 35, hasLegacyUnitUnknown: false, sources: [] },
      { skuId: skuB, productId, skuCode: "ELG-B", productName: "Elig Product", expiryDate: "2029-06-30", soldPhysicalPieces: 40, returnedPhysicalPieces: 0, remainingPhysicalPieces: 40, hasLegacyUnitUnknown: false, sources: [] }
    ]);
    if (url.pathname === "/api/v1/catalog/products") return json({ items: [{ id: productId, name: "Elig Product", brandName: "Test", piecesPerPack: 5 }], totalCount: 1, totalPages: 1, page: 1 });
    if (url.pathname === "/api/v1/catalog/skus") return json({ items: [{ id: skuA, productId, skuCode: "ELG-A", productName: "Elig Product", colorName: "Blue", size: "-1.00", piecesPerPack: 5, isActive: true }, { id: skuB, productId, skuCode: "ELG-B", productName: "Elig Product", colorName: "Green", size: "-2.00", piecesPerPack: 5, isActive: true }], totalCount: 2, totalPages: 1, page: 1 });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    return json({ items: [], totalCount: 0, totalPages: 1, page: 1 });
  });
  await page.goto("/en/#/operations", { waitUntil: "domcontentloaded" });
  await page.locator("#op-type").selectOption("Return");
  await page.locator("#op-source").selectOption(locationId);
  await page.locator("#op-merchant").selectOption(merchantId);
  const row = page.locator(".line-editor-row").first();
  await selectOperationLineSku(row, "ELG-B");
  const strip = row.locator(".op-line-merchant-eligibility");
  await expect(strip).toContainText("100 sold");
  await expect(strip).toContainText("25 returned");
  await expect(strip).toContainText("75 eligible");
  await expect(strip).toContainText(/Within eligible product balance/i);
  await row.locator(".op-line-qty").fill("16");
  await row.locator(".op-line-qty").dispatchEvent("change");
  await expect(strip).toContainText(/Exceeds product balance by 5 piece/i);
});
