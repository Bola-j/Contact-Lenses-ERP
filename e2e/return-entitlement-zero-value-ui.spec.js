const { test, expect } = require("@playwright/test");

test("zero-value historical return stays traceable without a settlement action", async ({ page }) => {
  const zeroId = "11111111-1111-1111-1111-111111111111";
  const payableId = "22222222-2222-2222-2222-222222222222";
  const zeroOperationId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  const payableOperationId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
  const changeId = "cccccccc-cccc-cccc-cccc-cccccccccccc";
  const changeOperationId = "dddddddd-dddd-dddd-dddd-dddddddddddd";
  const originalSaleId = "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee";
  const entitlement = (id, operationId, amount, originalSaleOperationId = null) => ({
    id,
    returnOperationId: operationId,
    originalSaleOperationId,
    beneficiaryKind: "Anonymous",
    normalAmount: amount,
    exceptionAmount: 0,
    sourceAvailable: 0,
    valuationAvailable: amount,
    reservedAmount: 0,
    settledAmount: 0,
    status: amount === 0 ? "NoSettlementRequired" : "Held"
  });

  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "return-entitlement-ui-token", user: { userId: "33333333-3333-3333-3333-333333333333", username: "admin", fullName: "Lensee Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/payments/return-entitlements") return json([
      entitlement(zeroId, zeroOperationId, 0, originalSaleId),
      entitlement(payableId, payableOperationId, 125),
      entitlement(changeId, changeOperationId, 80)
    ]);
    if (url.pathname === `/api/v1/operations/${zeroOperationId}`) return json({ id: zeroOperationId, operationNumber: "OP-2026-RET-001", operationType: "Return" });
    if (url.pathname === `/api/v1/operations/${payableOperationId}`) return json({ id: payableOperationId, operationNumber: "OP-2026-RET-002", operationType: "Return" });
    if (url.pathname === `/api/v1/operations/${changeOperationId}`) return json({ id: changeOperationId, operationNumber: "OP-2026-CHG-003", operationType: "Change" });
    if (url.pathname === `/api/v1/operations/${originalSaleId}`) return json({ id: originalSaleId, operationNumber: "OP-2026-SALE-044", operationType: "WholesaleSale" });
    if (url.pathname === "/api/v1/payments/finance-account-options" || url.pathname === "/api/v1/finance/accounts" || url.pathname === "/api/v1/crm/merchants" || url.pathname === "/api/v1/payments/collection-work") return json([]);
    if (url.pathname === "/api/v1/payments/kpis") return json({ totalActivity: {}, actuallyCollected: {}, remaining: {} });
    if (url.pathname.startsWith("/api/")) return json({ items: [] });
    return route.continue();
  });

  await page.goto("/en/#/payments", { waitUntil: "domcontentloaded" });
  await page.getByRole("tab", { name: "Approval inbox" }).click();

  const zeroRow = page.locator(`#return-entitlement-rows tr[data-return-entitlement-id="${zeroId}"]`);
  await expect(zeroRow).toContainText("OP-2026-RET-001");
  await expect(zeroRow).toContainText("OP-2026-SALE-044");
  await expect(zeroRow).toContainText("Return");
  await expect(zeroRow).toContainText("No settlement required");
  await expect(zeroRow).toContainText("Recorded for traceability; no payable amount is available to settle.");
  await expect(zeroRow.locator("[data-settle-return-entitlement]")).toHaveCount(0);
  await expect(page.locator(`#return-entitlement-rows tr[data-return-entitlement-id="${payableId}"] [data-settle-return-entitlement="${payableId}"]`)).toBeVisible();
  await expect(page.locator("#return-entitlement-rows")).not.toContainText("Change");
  await expect(page.locator(`#return-entitlement-rows tr[data-return-entitlement-id="${changeId}"]`)).toHaveCount(0);
});
