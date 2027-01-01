const { test, expect } = require("@playwright/test");

const merchantId = "44444444-4444-4444-4444-444444444444";

async function openMerchantAccount(page, { amountDue, creditAvailable }) {
  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "merchant-fifo-ui-token", user: { userId: "55555555-5555-5555-5555-555555555555", username: "admin", fullName: "Lensee Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/crm/merchants") return json({ items: [{ id: merchantId, businessName: "Ghazali Optics" }] });
    if (url.pathname === "/api/v1/users" || url.pathname === "/api/v1/payments/finance-account-options") return json([]);
    if (url.pathname === "/api/v1/payments/kpis") return json({ totalActivity: {}, actuallyCollected: {}, remaining: {} });
    if (url.pathname === `/api/v1/payments/merchant-accounts/${merchantId}`) return json({ balance: { amountDue, creditAvailable }, breakdown: { remainingOwed: amountDue, totalSales: 3400, netCollected: 3100, acceptedReturnValue: 0, additionalCharges: 0, balanceReductions: 0, refunds: 0 }, classification: { flags: [] }, profile: {} });
    if (url.pathname === `/api/v1/payments/merchant-accounts/${merchantId}/statement`) return json({ items: [] });
    if (url.pathname === `/api/v1/payments/merchant-accounts/${merchantId}/opening-balances`) return json([]);
    if (url.pathname === `/api/v1/payments/merchant-accounts/${merchantId}/orders`) return json([
      { operationId: "66666666-6666-6666-6666-666666666666", operationNumber: "OP-OLD-001", operationType: "WholesaleSale", status: "Confirmed", date: "2026-12-01T10:00:00Z", saleTotal: 3100, collectionsAllocated: 3100, acceptedReturns: 0, additionalCharges: 0, amountReductions: 0, refunds: 0, remaining: 0 },
      { operationId: "77777777-7777-7777-7777-777777777777", operationNumber: "OP-NEW-002", operationType: "WholesaleSale", status: "Confirmed", date: "2026-12-02T10:00:00Z", saleTotal: 300, collectionsAllocated: 0, acceptedReturns: 0, additionalCharges: 0, amountReductions: 0, refunds: 0, remaining: 300 }
    ]);
    if (url.pathname.startsWith("/api/")) return json({ items: [] });
    return route.continue();
  });

  await page.goto("/en/#/payments", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#payment-merchant option").filter({ hasText: "Ghazali Optics" })).toHaveCount(1);
  await page.locator("#payment-merchant").selectOption(merchantId);
  await page.getByRole("button", { name: "Show account" }).click();
  await expect(page.locator("#merchant-order-rows")).toContainText("OP-NEW-002");
}

test("merchant account explains opening-first oldest-sale allocation", async ({ page }) => {
  await openMerchantAccount(page, { amountDue: 300, creditAvailable: 0 });

  await expect(page.locator(".merchant-tool-card")).toContainText("applied first to opening receivables");
  await expect(page.locator("#merchant-order-rows")).toContainText("OP-OLD-001");
  await expect(page.locator("#merchant-order-rows tr").filter({ hasText: "OP-OLD-001" })).toContainText("0.00");
  await expect(page.locator("#merchant-order-rows tr").filter({ hasText: "OP-NEW-002" })).toContainText("300.00");
  await expect(page.locator("#merchant-balance-panel")).not.toContainText("Available account credit");
});

test("merchant credit appears only when account receivables are covered", async ({ page }) => {
  await openMerchantAccount(page, { amountDue: 0, creditAvailable: 125 });

  await expect(page.locator("#merchant-balance-panel")).toContainText("Available account credit");
  await expect(page.locator("#merchant-balance-panel")).toContainText("125.00");
});
