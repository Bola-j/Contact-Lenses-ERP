const { test, expect } = require("@playwright/test");
const {
  installApiBase, login, users, makeRunData, gotoRoute, selectOptionByText, apiJson, ensureCoreData,
  createOperationDraft, createChangeDraft, runLatestOperationAction, selectOperationLineSku, resetOperationEditor
} = require("./support/helpers");

// Live (isolated E2E stack) certification of merchant ledger-based returns with a
// manually entered expiry that does not exist in warehouse stock.
test.beforeEach(async ({ page }) => {
  await installApiBase(page);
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
});

test("live: unlinked merchant return with an unseen manual expiry posts stock once and shares the product balance", async ({ page }) => {
  test.setTimeout(240_000);
  const data = makeRunData("MRET");
  const unseenDisplay = "31/03/2035";
  const unseenIso = "2035-03-31";

  await ensureCoreData(page, data);
  await gotoRoute(page, "/operations");
  const receipt = await createOperationDraft(page, {
    type: "InventoryReceipt", destinationText: /Roxy|Main/i, skuText: data.product, quantity: "20",
    expiry: data.expiry, supplier: `${data.runId} Supplier`, invoice: `${data.runId}-INV`
  });
  await runLatestOperationAction(page, "InventoryReceipt", /Confirm/i, receipt.operationNumber);

  const wholesale = await createOperationDraft(page, {
    type: "WholesaleSale", skuText: data.product, quantity: "3", price: "125", expiry: data.expiry,
    merchantText: data.merchant, paymentMethod: "MerchantAccount", sourceText: /Roxy|Main/i
  });
  await runLatestOperationAction(page, "WholesaleSale", /Confirm/i, wholesale.operationNumber);
  await runLatestOperationAction(page, "WholesaleSale", /Ship/i, wholesale.operationNumber);
  await runLatestOperationAction(page, "WholesaleSale", /Receive/i, wholesale.operationNumber);
  await runLatestOperationAction(page, "WholesaleSale", /Complete/i, wholesale.operationNumber);

  // Return without choosing an invoice, entering an expiry that is absent from warehouse stock.
  await resetOperationEditor(page);
  await page.locator("#op-type").selectOption("Return");
  await selectOptionByText(page.locator("#op-source"), /Roxy|Main/i);
  await selectOptionByText(page.locator("#op-merchant"), data.merchant);
  await expect(page.locator("#op-return-source")).toHaveValue("");
  const row = page.locator("#op-lines .line-editor-row").first();
  await selectOperationLineSku(row, data.product);
  await expect(row.locator(".op-line-expiry")).toBeVisible();
  await row.locator(".op-line-expiry").fill(unseenDisplay);
  await row.locator(".op-line-expiry").dispatchEvent("change");
  await row.locator(".op-line-qty").fill("1");
  await row.locator(".op-line-price").fill("100");
  await expect(row.locator(".op-line-merchant-eligibility")).toContainText(/eligible/i);
  await expect(row.locator(".op-line-expiry")).toHaveValue(unseenDisplay);
  const [created] = await Promise.all([
    page.waitForResponse((value) => value.url().split("?")[0].endsWith("/api/v1/operations") && value.request().method() === "POST"),
    page.locator("#operation-submit-button").click()
  ]);
  expect(created.status()).toBe(201);
  const draft = await created.json();
  expect(draft.operationNumber).toBeTruthy();

  await page.locator("#operations-show-completed").check({ force: true }).catch(() => undefined);
  await runLatestOperationAction(page, "Return", /Confirm/i, draft.operationNumber);

  // Persisted state: inventory received the actual expiry exactly once.
  const batches = await apiJson(page, "GET", "/api/v1/inventory/batches?page=1&pageSize=200&includeEmpty=false");
  const items = Array.isArray(batches.data) ? batches.data : batches.data?.items || [];
  const created2035 = items.filter((batch) => batch.productName === data.product && String(batch.expiryDate || "").startsWith(unseenIso));
  expect(created2035.length).toBe(1);
  expect(created2035[0].packQuantity ?? created2035[0].quantity).toBe(1);

  // Reload: the completed return shows its saved expiry and a single entitlement exists.
  const operations = await apiJson(page, "GET", "/api/v1/operations?page=1&pageSize=50&includeCompleted=true");
  const operationList = Array.isArray(operations.data) ? operations.data : operations.data?.items || [];
  const saved = operationList.find((operation) => operation.operationNumber === draft.operationNumber);
  expect(saved?.status).toBe("Confirmed");
  const entitlements = await apiJson(page, "GET", "/api/v1/payments/return-entitlements");
  const matching = (Array.isArray(entitlements.data) ? entitlements.data : entitlements.data?.items || [])
    .filter((entitlement) => entitlement.returnOperationId === saved.id);
  expect(matching.length).toBe(1);

  // Return more physical pieces than the merchant has remaining. The same
  // confirmation must collect the explanation and create one full-value claim.
  await resetOperationEditor(page);
  await page.locator("#op-type").selectOption("Return");
  await selectOptionByText(page.locator("#op-source"), /Roxy|Main/i);
  await selectOptionByText(page.locator("#op-merchant"), data.merchant);
  const excessRow = page.locator("#op-lines .line-editor-row").first();
  await selectOperationLineSku(excessRow, data.product);
  await excessRow.locator(".op-line-expiry").fill(unseenDisplay);
  await excessRow.locator(".op-line-expiry").dispatchEvent("change");
  await excessRow.locator(".op-line-qty").fill("5");
  await excessRow.locator(".op-line-price").fill("100");
  const [excessCreated] = await Promise.all([
    page.waitForResponse((r) => r.url().split("?")[0].endsWith("/api/v1/operations") && r.request().method() === "POST"),
    page.locator("#operation-submit-button").click()
  ]);
  expect(excessCreated.status()).toBe(201);
  const excess = await excessCreated.json();
  await page.locator("#operations-show-completed").check({ force: true }).catch(() => undefined);
  const excessAction = page.locator(`tr[data-operation-number="${excess.operationNumber}"]`).getByRole("button", { name: /Confirm/i });
  await excessAction.click();
  const dialog = page.locator('[role="alertdialog"]');
  await expect(dialog).toBeVisible();
  await expect(dialog.locator("[data-confirm-exception]")).toBeChecked();
  await dialog.locator("[data-dialog-confirm]").click();
  await expect(dialog.locator("[data-confirm-error]")).toBeVisible();
  await dialog.locator("[data-confirm-exception-reason]").fill("Damaged pieces received from merchant");
  const [confirmed] = await Promise.all([
    page.waitForResponse((r) => r.url().includes(`/operations/${excess.id}/confirm`) && r.request().method() === "POST"),
    dialog.locator("[data-dialog-confirm]").click()
  ]);
  expect(confirmed.ok()).toBeTruthy();
  await expect(dialog).toBeHidden();
  const claims = await apiJson(page, "GET", "/api/v1/payments/return-entitlements");
  const excessClaims = (Array.isArray(claims.data) ? claims.data : claims.data?.items || [])
    .filter((claim) => claim.returnOperationId === excess.id);
  expect(excessClaims).toHaveLength(1);
  expect(excessClaims[0].normalAmount + excessClaims[0].exceptionAmount).toBe(500);

  await resetOperationEditor(page);
  const exchange = await createChangeDraft(page, data);
  await page.locator("#operations-show-completed").check({ force: true }).catch(() => undefined);
  await page.locator(`tr[data-operation-number="${exchange.operationNumber}"]`).getByRole("button", { name: /Confirm/i }).click();
  await expect(dialog).toBeVisible();
  await expect(dialog.locator("[data-confirm-exception]")).not.toBeChecked();
  await dialog.locator("[data-confirm-exception]").check();
  await expect(dialog.locator("[data-confirm-exception-reason]")).toBeVisible();
  await dialog.locator("[data-confirm-exception-reason]").fill("Customer requested a different item");
  const [exchangeConfirmed] = await Promise.all([
    page.waitForResponse((r) => r.url().includes(`/operations/${exchange.id}/confirm`) && r.request().method() === "POST"),
    dialog.locator("[data-dialog-confirm]").click()
  ]);
  expect(exchangeConfirmed.ok()).toBeTruthy();
  await expect(dialog).toBeHidden();
});
