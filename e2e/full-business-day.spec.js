const { test, expect } = require("@playwright/test");
const {
  installApiBase,
  login,
  logout,
  users,
  makeRunData,
  gotoRoute,
  openOtherPaymentsPanel,
  selectOptionByText,
  ensureCoreData,
  openMerchantDetail,
  createOperationDraft,
  createSupplyReceipt,
  runLatestOperationAction,
  runOperationActionByNumber,
  expectDownload,
  accountantIdByUsername,
  paymentForOperation, apiJson,
  paymentQueueRowById
} = require("./support/helpers");

test.beforeEach(async ({ page }) => {
  await installApiBase(page);
});

test("full business day: catalog, CRM, inventory, operations, payments, reports, notifications, stocktake", async ({ page }) => {
  test.setTimeout(300_000);
  const data = makeRunData("DAY");

  await login(page, process.env.LENSEE_CERT_ROLE === "ERPAdmin" ? users.erpAdmin : users.admin);
  await ensureCoreData(page, data);

  await gotoRoute(page, "/notifications");
  await expect(page.locator("#notification-list")).toBeVisible();

  await createSupplyReceipt(page, {
    skuText: data.product,
    quantity: "20",
    price: "75",
    lot: data.mainLot,
    expiry: data.expiry,
    supplier: `${data.runId} Supplier`,
    invoice: `${data.runId}-INV`
  });

  await gotoRoute(page, "/operations");
  await createOperationDraft(page, {
    type: "WarehouseTransfer",
    skuText: data.product,
    quantity: "5",
    expiry: data.expiry,
    destinationText: /Retail|Online|Mohamed/i
  });
  await runLatestOperationAction(page, "WarehouseTransfer", /Confirm/i);
  await runLatestOperationAction(page, "WarehouseTransfer", /Ship/i);
  await runLatestOperationAction(page, "WarehouseTransfer", /Receive/i);

  const sale = await createOperationDraft(page, {
    type: "RetailSale",
    skuText: data.product,
    quantity: "2",
    price: "125",
    expiry: data.expiry,
    paymentMethod: "CashHandToHand",
    buyerName: `${data.runId} payment buyer`,
    sourceText: /Roxy|Main/i
  });
  await runOperationActionByNumber(page, sale.operationNumber, /Confirm/i);
  await expect(page.locator(`#operation-rows tr[data-operation-number="${sale.operationNumber}"]`)).toContainText(/Completed/i);
  const payment = await paymentForOperation(page, sale.id);
  const accountList = await apiJson(page, "GET", "/api/v1/finance/accounts");
  expect(accountList.response.ok()).toBeTruthy();
  let cashAccount = (accountList.data || []).find((account) => account.type === "CashOnHand");
  if (!cashAccount) {
    const accountCreate = await apiJson(page, "POST", "/api/v1/finance/accounts", { name: `${data.runId} Main Cash`, type: "CashOnHand", reference: data.runId });
    expect(accountCreate.response.ok()).toBeTruthy();
    cashAccount = accountCreate.data;
  }
  expect(cashAccount?.id).toBeTruthy();

  const walkInSale = await createOperationDraft(page, {
    type: "RetailSale",
    skuText: data.product,
    quantity: "1",
    price: "150",
    expiry: data.expiry,
    sourceText: /Retail|Online|Mohamed/i,
    paymentMethod: "CashHandToHand",
    buyerName: `${data.runId} Walk-in buyer`
  });
  await runLatestOperationAction(page, "RetailSale", /Confirm/i);
  await expect(page.locator(`#operation-rows tr[data-operation-number="${walkInSale.operationNumber}"]`)).toContainText(/Completed/i);

  await gotoRoute(page, "/payments");
  await openOtherPaymentsPanel(page);
  await expect(paymentQueueRowById(page, payment.id)).toBeVisible();
  await paymentQueueRowById(page, payment.id).getByRole("button", { name: "Use" }).click();
  await expect(page.locator("#collection-merchant-field")).toBeHidden();
  await page.locator("#collection-source-reference").fill(payment.operationNumber || payment.id);
  await page.locator("#collection-amount").fill("250");
  await page.locator("#collection-method").selectOption("CashHandToHand");
  await page.locator("#collection-finance-account").selectOption(cashAccount.id);
  await page.locator("#collection-date").fill("07/07/2026");
  await page.locator("#collection-notes").fill(`${data.runId} full payment`);
  const [collectionResponse] = await Promise.all([
    page.waitForResponse((response) => response.url().includes("/api/v1/payments/collections") && response.request().method() === "POST"),
    page.locator("#unified-collection-form button[type='submit']").click()
  ]);
  expect(collectionResponse.ok()).toBeTruthy();
  const collection = await collectionResponse.json();
  await expect(page.locator("#notification-area")).toContainText(/collection submitted|approval/i);
  const paymentDetailResult = await apiJson(page, "GET", `/api/v1/payments/${payment.id}`);
  expect(paymentDetailResult.response.ok()).toBeTruthy();
  const submittedSubLog = (paymentDetailResult.data?.subLogs || paymentDetailResult.data?.SubLogs || []).find((item) => /PendingAdminReview|PendingReview/i.test(item.status));
  expect(submittedSubLog?.id).toBeTruthy();
  const approval = await apiJson(page, "POST", `/api/v1/payments/sub-logs/${submittedSubLog.id}/approve`);
  if (!approval.response.ok()) throw new Error(`Collection approval failed with ${approval.response.status()}: ${JSON.stringify(approval.data)}`);

  await gotoRoute(page, "/operations");
  await page.locator("#op-type").selectOption("Return");
  await expect(page.locator("#op-return-source")).toBeVisible();
  await expect(page.locator("#op-return-source")).toHaveJSProperty("required", false);
  await selectOptionByText(page.locator("#op-merchant"), data.merchant);
  await expect(page.locator("#op-return-source")).toHaveJSProperty("required", false);
  await page.locator("#operation-editor-reset").click();
  const correctionSale = await createOperationDraft(page, {
    type: "WholesaleSale", skuText: data.product, quantity: "2", price: "125",
    expiry: data.expiry, merchantText: data.merchant, sourceText: /Roxy|Main/i,
    paymentMethod: "MerchantAccount"
  });
  await runOperationActionByNumber(page, correctionSale.operationNumber, /Confirm/i);
  await runOperationActionByNumber(page, correctionSale.operationNumber, /Ship/i);
  await runOperationActionByNumber(page, correctionSale.operationNumber, /Receive/i);
  await runOperationActionByNumber(page, correctionSale.operationNumber, /Complete/i);
  await createOperationDraft(page, {
    type: "Return",
    skuText: data.product,
    quantity: "1",
    expiry: data.expiry,
    merchantText: data.merchant,
    sourceText: /Roxy|Main/i,
    paymentMethod: "MerchantAccount"
  });
  await runLatestOperationAction(page, "Return", /Confirm/i);
  await expect(page.locator("#op-type option[value='Change']")).toHaveCount(1);

  await gotoRoute(page, "/stocktakes");
  await expect(page.locator("#stocktake-create-form")).toBeVisible();
  await expect(page.locator("#stocktake-count")).not.toContainText(/Loading/i);
  await selectOptionByText(page.locator("#stocktake-location"), /Roxy|Main/i);
  await expect(page.locator("#stocktake-location option:checked")).toContainText(/Roxy|Main/i);
  await page.locator("#stocktake-notes").fill(`${data.runId} stocktake`);
  await Promise.all([
    page.waitForResponse((response) =>
      response.url().includes("/api/v1/stocktakes") &&
      response.request().method() === "POST" &&
      response.status() === 201),
    page.locator("#stocktake-create-form button[type='submit']").click()
  ]);
  await expect(page.locator("#stocktake-detail")).toContainText(/Draft|stocktake/i);
  const stocktakeLine = page.locator(".stocktake-line-row").first();
  await stocktakeLine.locator(".stocktake-line-search").fill(data.product);
  const stocktakeResults = stocktakeLine.locator(".op-line-search-results");
  await expect(stocktakeResults).toBeVisible();
  const availableStocktakeResults = stocktakeResults.locator(".op-line-search-result:not([disabled])");
  await expect(availableStocktakeResults.first()).toBeVisible({ timeout: 25_000 });
  const matchingStocktakeResult = availableStocktakeResults.filter({ hasText: data.product }).first();
  const stocktakeResult = await matchingStocktakeResult.count()
    ? matchingStocktakeResult
    : await availableStocktakeResults.count() === 1 ? availableStocktakeResults.first() : null;
  expect(stocktakeResult, "Expected a unique stocktake SKU result for the created product").not.toBeNull();
  await stocktakeResult.click();
  await expect(stocktakeLine.locator(".stocktake-line-sku")).not.toHaveValue("");
  await page.locator(".stocktake-line-expiry").first().fill(data.expiry);
  await page.locator(".stocktake-line-pack-count").first().fill("1");
  await page.locator(".stocktake-line-piece-count").first().fill("0");
  await Promise.all([
    page.waitForResponse((response) =>
      response.url().includes("/api/v1/stocktakes/") &&
      response.url().includes("/lines") &&
      response.request().method() === "PUT" &&
      response.ok()),
    page.locator("#stocktake-lines-form button[type='submit']").click()
  ]);
  await expect(page.locator("#stocktake-detail")).toContainText(data.product);
  await page.locator("#stocktake-confirm").click();
  await page.locator('[role="alertdialog"] [data-dialog-confirm]').click();
  await expect(page.locator("#notification-area")).toContainText(/Stocktake confirmed/i);
  await expect(page.locator("#stocktake-detail")).toContainText(/Confirmed|confirmed/i);

  await gotoRoute(page, "/crm");
  await openMerchantDetail(page, data);
  await expect(page.locator("#merchant-detail-panel")).toContainText(/Balance|Merchant Batch History|WholesaleSale/i);

  await gotoRoute(page, "/reports");
  await page.locator('[data-report-grouping="stock"]').selectOption("product");
  await expectDownload(page, () => page.locator('[data-download-report="stock"][data-export-format="csv"]').click());
  await expect(page.locator("#report-exports")).toBeVisible();
});
