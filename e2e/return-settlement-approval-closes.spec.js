const { test, expect } = require("@playwright/test");

test("approving a return cash settlement posts it and closes the payout step", async ({ page }) => {
  const adjustmentId = "11111111-1111-1111-1111-111111111111";
  const entitlementId = "22222222-2222-2222-2222-222222222222";
  let adjustmentStatus = "PendingApproval";
  let approveCalls = 0;
  let payoutCalls = 0;

  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const method = route.request().method();
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "return-settlement-admin-token", user: { userId: "33333333-3333-3333-3333-333333333333", username: "admin", fullName: "Lensee Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/payments/finance-account-options" || url.pathname === "/api/v1/finance/accounts") return json([]);
    if (url.pathname === "/api/v1/payments/collection-work" || url.pathname === "/api/v1/payments/return-entitlements") return json([]);
    if (url.pathname === "/api/v1/payments/adjustments" && method === "GET") return json([{
      id: adjustmentId,
      returnEntitlementId: entitlementId,
      adjustmentType: "CashRefund",
      amount: 2600,
      status: adjustmentStatus,
      refundPaymentMethod: "CashHandToHand",
      createdByName: "Lensee Admin"
    }]);
    if (url.pathname === `/api/v1/payments/adjustments/${adjustmentId}/approve` && method === "POST") {
      approveCalls += 1;
      adjustmentStatus = "Completed";
      return json({ id: adjustmentId, returnEntitlementId: entitlementId, adjustmentType: "CashRefund", amount: 2600, status: "Completed" });
    }
    if (url.pathname === `/api/v1/payments/adjustments/${adjustmentId}/payout` && method === "POST") {
      payoutCalls += 1;
      return json({ id: adjustmentId, status: "Completed" });
    }
    if (url.pathname === "/api/v1/payments/merchant-account-payments" || url.pathname === "/api/v1/payments/merchant-account-payments/history" || url.pathname === "/api/v1/payments/other-payments/history" || url.pathname === "/api/v1/payments" || url.pathname === "/api/v1/payments/audit") return json({ items: [], page: 1, pageSize: 50, totalCount: 0 });
    if (url.pathname === "/api/v1/payments/kpis") return json({ totalActivity: {}, actuallyCollected: {}, remaining: {} });
    if (url.pathname.startsWith("/api/")) return json({});
    return route.continue();
  });

  await page.goto("/en/#/payments", { waitUntil: "domcontentloaded" });
  await page.getByRole("tab", { name: "Approval inbox" }).click();
  const approve = page.locator(`#financial-adjustment-rows [data-inbox-adjustment-approve="${adjustmentId}"]`);
  await expect(approve).toBeVisible();
  await approve.click();
  await page.locator(".dialog-card [data-dialog-confirm]").click();

  await expect.poll(() => approveCalls).toBe(1);
  await expect(page.locator("#notification-area")).toContainText("Return settlement approved and completed.");
  await expect(page.locator(`#financial-adjustment-rows [data-inbox-adjustment-payout="${adjustmentId}"]`)).toHaveCount(0);
  await expect(page.locator(`#financial-adjustment-rows [data-inbox-adjustment-approve="${adjustmentId}"]`)).toHaveCount(0);
  expect(payoutCalls).toBe(0);
});
