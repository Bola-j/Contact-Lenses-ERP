const { test, expect } = require("@playwright/test");
const {
  installApiBase, login, logout, users, makeRunData, ensureCoreData,
  gotoRoute, createOperationDraft, runOperationActionByNumber, selectOptionByText
} = require("./support/helpers");

test("focused company chain: warehouse, ERP, accounting and management", async ({ page, baseURL }) => {
  test.skip(process.env.LENSEE_COMPANY_QA !== '1', 'Requires isolated shared-company QA');
  expect(baseURL).toBe('http://127.0.0.1:54220');
  expect(process.env.LENSEE_E2E_API_URL).toBe('http://127.0.0.1:56220');
  test.setTimeout(180_000);
  await installApiBase(page);
  const data = makeRunData("COMPANY");

  await login(page, users.admin);
  await ensureCoreData(page, data);
  await gotoRoute(page, "/operations");
  const receipt = await createOperationDraft(page, {
    type: 'InventoryReceipt', destinationText: /Roxy/i, skuText: data.product,
    quantity: '5', expiry: data.expiry, supplier: data.runId+' Supplier', invoice: data.runId+'-INV'
  });
  await runOperationActionByNumber(page, receipt.operationNumber, /Confirm/i);
  const sale = await createOperationDraft(page, {
    type: "WholesaleSale",
    skuText: data.product,
    quantity: "1",
    price: "125",
    expiry: data.expiry,
    sourceText: /Roxy/i,
    paymentMethod: "MerchantAccount",
    merchantText: data.merchant
  });
  for (const action of [/Confirm/i,/Ship/i,/Receive/i,/Complete/i])
    await runOperationActionByNumber(page, sale.operationNumber, action);
  await expect(page.locator(`#operation-rows tr[data-operation-number="${sale.operationNumber}"]`)).toContainText(/Completed/i);

  await logout(page);
  await login(page, users.roxyClerk);
  await gotoRoute(page, '/inventory');
  await page.locator('#inventory-sku-search').fill(data.product);
  const sku=page.locator('#inventory-sku-results [data-inventory-sku-id]').first();
  await expect(sku).toBeVisible();
  await sku.click();
  await expect(page.locator('#inventory-balances tr').filter({hasText:data.product}).locator('td').nth(2)).toContainText(/4\s*packs/i);

  await logout(page);
  await login(page, users.erpAdmin);
  await gotoRoute(page, '/operations');
  await page.locator('#operations-show-completed').check();
  await expect(page.locator(`#operation-rows tr[data-operation-number="${sale.operationNumber}"]`)).toContainText(/Completed/i);

  await logout(page);
  await login(page, users.accountant);
  await gotoRoute(page, "/payments");
  await page.locator('[data-payment-view="merchant"]').click();
  await selectOptionByText(page.locator('#payment-merchant'), data.merchant);
  await page.locator('#load-merchant-balance').click();
  await expect(page.locator('#merchant-balance-panel')).toContainText(/125/);
  await page.locator('#merchant-collection-toggle').click();
  await expect(page.locator('#unified-collection-form')).toBeVisible();
  await page.locator('#collection-source-reference').fill(sale.operationNumber);
  await page.locator('#collection-source-reference').blur();
  await expect(page.locator('#collection-operation-preview')).toContainText(sale.operationNumber);
  await page.locator('#collection-amount').fill('125');
  await page.locator('#collection-method').selectOption('CashHandToHand');
  const account=page.locator('#collection-finance-account');
  await expect.poll(()=>account.locator('option:not([value=""])').count()).toBeGreaterThan(0);
  await selectOptionByText(account,/cash/i);
  await page.locator('#collection-notes').fill(data.runId+' collection');
  const [submitted]=await Promise.all([
    page.waitForResponse(r=>r.request().method()==='POST'&&r.url().includes('/collections')),
    page.locator('#unified-collection-form button[type="submit"]').click()
  ]);
  expect(submitted.ok()).toBeTruthy();
  await expect(page.locator('#notification-area')).toContainText(/approval|submitted|sent/i);

  await logout(page);
  await login(page, users.admin);
  await gotoRoute(page, "/payments");
  await page.locator('[data-payment-view="merchant"]').click();
  await selectOptionByText(page.locator('#payment-merchant'), data.merchant);
  await page.locator('#load-merchant-balance').click();
  await expect(page.locator('#merchant-balance-panel')).toContainText(/125/);
  const approve=page.locator('#merchant-collection-draft-rows').getByRole('button',{name:'Approve'}).first();
  await expect(approve).toBeVisible();
  await approve.click();
  const [posted]=await Promise.all([
    page.waitForResponse(r=>r.request().method()==='POST'&&/\/collections\/[^/]+\/approve/.test(r.url())),
    page.locator('[data-dialog-confirm]').click()
  ]);
  expect(posted.ok()).toBeTruthy();
  await expect(page.locator('#notification-area')).toContainText(/approved|posted/i);
  await page.locator('#load-merchant-balance').click();
  await expect(page.locator('#merchant-balance-panel .merchant-account-answer.is-due strong')).toHaveText('0.00');

  await logout(page);
  await login(page, users.clevel);
  await gotoRoute(page, "/reports");
  await expect(page.locator("#page-title")).toBeVisible();
  await expect(page.locator('#report-operations')).toContainText(sale.operationNumber);
  const paymentRow = page.locator('#report-payments tbody tr').filter({ hasText: sale.operationNumber });
  await expect(paymentRow).toBeVisible();
  await expect(paymentRow.locator('td').nth(4)).toContainText('125.00');
  await expect(paymentRow.locator('td').nth(5)).toContainText('0.00');
});
