const { test, expect } = require("@playwright/test");

test("return settlement remaining includes the reserved payout", async ({ page }) => {
  const operationId = "11111111-1111-1111-1111-111111111111";
  const operationNumber = "OP-QA-RETURN-BALANCE";

  await page.route("**/api/v1/**", async (route) => {
    const { pathname } = new URL(route.request().url());
    switch (pathname) {
      case "/api/v1/auth/refresh":
        return route.fulfill({ json: { accessToken: "test-token", user: {
          userId: "22222222-2222-2222-2222-222222222222", username: "qa", fullName: "QA Admin", role: "Admin"
        } } });
      case "/api/v1/payments/return-entitlements":
        return route.fulfill({ json: [{
          id: "33333333-3333-3333-3333-333333333333",
          returnOperationId: operationId,
          beneficiaryKind: "Anonymous",
          status: "Reserved",
          sourceAvailable: 0,
          valuationAvailable: 350,
          reservedAmount: 300,
          settledAmount: 200,
          remainingSettlementAmount: 650
        }] });
      case `/api/v1/operations/${operationId}`:
        return route.fulfill({ json: { operationNumber, operationType: "Return" } });
      default:
        return route.fulfill({ json: { items: [], count: 0 } });
    }
  });

  await page.goto("/en/#/payments");
  await page.getByRole("tab", { name: "Approval inbox" }).click();
  const row = page.getByRole("row").filter({ hasText: operationNumber });
  await expect(row).toContainText("Return settlement remaining: 650.00");
  await expect(row.getByRole("cell", { name: "300.00", exact: true })).toBeVisible();
  await expect(row.getByRole("cell", { name: "200.00", exact: true })).toBeVisible();
});
