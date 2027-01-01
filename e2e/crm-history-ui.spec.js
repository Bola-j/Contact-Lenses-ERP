const { test, expect } = require("@playwright/test");
const {
  installApiBase,
  login,
  users,
  makeRunData,
  gotoRoute,
  expectNotice,
  selectOptionByText,
  ensureCoreData,
  createOperationDraft,
  runLatestOperationAction
} = require("./support/helpers");

test.beforeEach(async ({ page }) => {
  await installApiBase(page);
  page.on("console", async (message) => {
    if (message.type() !== "error" || !/Merchant (?:list|detail|batch history) workspace failed/.test(message.text())) return;
    const handles = message.args();
    const details = await Promise.all(handles.map(async (handle) => {
      try {
        return await handle.evaluate((value) => {
          if (!value || typeof value !== "object") return value;
          const error = value.exception;
          return {
            stage: value.stage,
            exception: error ? { name: error.name, message: error.message, stack: error.stack } : undefined
          };
        });
      } catch {
        return message.text();
      }
    }));
    console.error("[CRM browser diagnostic]", JSON.stringify(details));
  });
  await login(page, users.admin);
});

test("CRM detail and batch history render a completed merchant sale", async ({ page }) => {
  const data = makeRunData("CRM-HISTORY");
  await ensureCoreData(page, data);

  await gotoRoute(page, "/operations");
  const receipt = await createOperationDraft(page, {
    type: "InventoryReceipt",
    destinationText: /Roxy|Main/i,
    skuText: data.product,
    quantity: "8",
    expiry: data.expiry,
    supplier: `${data.runId} Supplier`,
    invoice: `${data.runId}-INV`
  });
  await runLatestOperationAction(page, "InventoryReceipt", /Confirm/i, receipt.operationNumber);

  const sale = await createOperationDraft(page, {
    type: "WholesaleSale",
    skuText: data.product,
    quantity: "2",
    price: "125",
    expiry: data.expiry,
    merchantText: data.merchant,
    paymentMethod: "MerchantAccount",
    sourceText: /Roxy|Main/i
  });
  await runLatestOperationAction(page, "WholesaleSale", /Confirm/i, sale.operationNumber);
  await runLatestOperationAction(page, "WholesaleSale", /Ship/i, sale.operationNumber);
  await runLatestOperationAction(page, "WholesaleSale", /Receive/i, sale.operationNumber);
  await runLatestOperationAction(page, "WholesaleSale", /Complete/i, sale.operationNumber);

  await gotoRoute(page, "/crm");
  const row = page.locator("#merchant-rows tr", { hasText: data.merchant }).first();
  await expect(row).toBeVisible();
  await row.locator("[data-view-merchant]").click();
  const panel = page.locator("#merchant-detail-panel");
  await expect(panel).toContainText(data.merchant);
  await expect(panel).toContainText(sale.operationNumber);
  await expect(panel).toContainText(data.expiry);
  await expect(panel).not.toContainText("The workspace request failed");

  await row.locator("[data-batch-history-merchant]").click();
  await expect(panel).toContainText(data.product);
  await expect(panel).toContainText("6");
  await expect(panel).not.toContainText("The workspace request failed");
  await expectNotice(page, /Merchant batch history loaded/i);

  await gotoRoute(page, "/payments");
  await page.locator("#payment-merchant-search").fill(data.merchant);
  await page.locator("#payment-merchant").selectOption({ label: data.merchant });
  await page.locator("#load-merchant-balance").click();
  await expect(page.locator("#merchant-balance-panel")).toContainText("250.00");
  await expect(page.locator("#merchant-statement-rows")).toContainText(sale.operationNumber);
  await expect(page.locator("body")).not.toContainText("The workspace request failed");

  await gotoRoute(page, "/crm");
  await page.locator("#language-toggle").click();
  await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
  const arabicRow = page.locator("#merchant-rows tr", { hasText: data.merchant }).first();
  await arabicRow.locator("[data-view-merchant]").click();
  await expect(page.locator("#merchant-detail-panel")).toContainText(data.product);
});
