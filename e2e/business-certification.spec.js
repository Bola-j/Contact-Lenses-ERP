const { test, expect } = require("@playwright/test");
const fs = require("node:fs");
const path = require("node:path");
test.use({ trace: "off", video: "off", screenshot: "off" });

test("MOVE-01 confirms an expiry-tracked receipt without a lot and expands the matching batch", async ({page, baseURL}) => {
  const role = process.env.LENSEE_CERT_ROLE;
  test.skip(!role, "Requires a separate local QA instance.");
  const port = Number(process.env.LENSEE_E2E_FRONTEND_PORT);
  expect(port).toBeTruthy();
  expect(baseURL).toBe("http://127.0.0.1:" + port);
  expect(process.env.LENSEE_E2E_API_URL).toBe("http://127.0.0.1:" + (port + 1999));
  const {installApiBase, login, users, makeRunData, ensureCoreData, gotoRoute, createOperationDraft,
    runLatestOperationAction, apiJson} = require("./support/helpers");
  await installApiBase(page);
  await login(page, role === "Admin" ? users.admin : users.erpAdmin);
  const data = makeRunData("CERT");
  await ensureCoreData(page, data);
  await gotoRoute(page, "/operations");
  const receipt = await createOperationDraft(page, {type:"InventoryReceipt", skuText:data.product,
    quantity:"10", expiry:data.expiry, supplier:data.runId+" Supplier", invoice:data.runId+"-INV"});
  expect(receipt.operationNumber).toBeTruthy();
  await runLatestOperationAction(page, "InventoryReceipt", /Confirm/i, receipt.operationNumber);
  await gotoRoute(page, "/inventory");
  const product = page.locator("#inventory-product");
  const option = product.locator("option").filter({hasText:data.runId}).first();
  await expect(option).toBeAttached();
  await product.selectOption(await option.getAttribute("value"));
  await page.locator("#inventory-batches-section").scrollIntoViewIfNeeded();
  const group = page.locator("#inventory-batches .inventory-batch-group-row").filter({hasText:data.product});
  await expect(group).toHaveCount(1);
  await expect(group.locator("td").nth(3).locator("strong")).toHaveText("10");
  await expect(group.locator("td").nth(2)).toContainText("2031");
  const toggle = group.locator("[data-batch-group-toggle]");
  await toggle.click();
  await expect(toggle).toHaveAttribute("aria-expanded", "true");
  await expect(page.locator("#"+await toggle.getAttribute("aria-controls"))).toBeVisible();
  const sku = receipt.lines[0].skuId;
  const {response,data: batches}=await apiJson(page,"GET","/api/v1/inventory/batches?skuId="+sku+"&pageSize=20");
  expect(response.ok()).toBeTruthy();
  expect(batches.items.filter(b=>b.skuId===sku)).toEqual([expect.objectContaining({
    expiryDate:"2031-06-01",packQuantity:10,lotNumber:null
  })]);
});

test("isolated boot and health timings", async ({ page, baseURL }) => {
  const role = process.env.LENSEE_CERT_ROLE;
  test.skip(!role, "Run only against an isolated certification stack.");
  const expectedURL = "http://127.0.0.1:" + Number(process.env.LENSEE_E2E_FRONTEND_PORT);
  if (baseURL !== expectedURL) throw new Error("Certification requires the isolated role-specific URL.");
  const events = [];
  const start = Date.now();
  page.on("response", response => {
    const pathname = new URL(response.url()).pathname;
    if (pathname === "/health" || pathname === "/ready") {
      events.push({ path: pathname, status: response.status(), elapsedMs: Date.now() - start });
    }
  });
  await page.goto("/#/login");
  await expect(page.locator("#login-form")).toBeVisible();
  const loginVisibleMs = Date.now() - start;
  const response = await page.request.get("/ready");
  const dir = path.resolve("artifacts/overnight/business-certification/browser");
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(path.join(dir, role + "-boot.json"), JSON.stringify({
    role, loginVisibleMs, healthEvents: events, readyStatus: response.status(), totalMs: Date.now() - start
  }, null, 2));
  expect(response.ok()).toBeTruthy();
});

test("isolated privileged role workspace discovery", async ({ page, baseURL }) => {
  const role = process.env.LENSEE_CERT_ROLE;
  test.skip(!role, "Run only against an isolated certification stack.");
  if (!["Admin", "ERPAdmin"].includes(role) || !process.env.LENSEE_E2E_PASSWORD) {
    throw new Error("An isolated certification role and password are required.");
  }
  const expectedURL = "http://127.0.0.1:" + Number(process.env.LENSEE_E2E_FRONTEND_PORT);
  if (baseURL !== expectedURL) throw new Error("Certification requires the isolated role-specific URL.");
  await page.addInitScript(() => localStorage.setItem("lensee.language", "en"));
  await page.goto("/#/login");
  await page.locator("#username").fill(role === "Admin" ? "e2e_admin" : "e2e_erp_admin");
  await page.locator("#password").fill(process.env.LENSEE_E2E_PASSWORD);
  await page.locator("#login-submit").click();
  await page.waitForURL(/#\/dashboard/);
  await expect(page.locator("#page-title")).toContainText("Overview");
  const evidence = { role, navigation: [], pages: [] };
  evidence.navigation = await page.locator("#nav a").evaluateAll(links => links.map(a => ({
    href: a.getAttribute("href"), label: a.innerText.trim()
  })));
  for (const item of evidence.navigation.filter(item => item.href?.startsWith("#/"))) {
    const currentHash = await page.evaluate(() => location.hash);
    const previousView = await page.locator("#view > *").first().elementHandle();
    await page.locator(`#nav a[href="${item.href}"]`).click();
    await expect(page.locator("#route-label")).toHaveText(item.label);
    if (currentHash !== item.href && previousView) {
      await expect.poll(() => previousView.evaluate(element => element.isConnected).catch(() => false)).toBe(false);
    }
    await expect(page.locator("#page-title")).toBeVisible();
    evidence.pages.push({
      route: item.href,
      title: await page.locator("#page-title").innerText(),
      actions: await page.locator("#view button:visible").evaluateAll(buttons => buttons.map(b => ({
        label: (b.innerText || b.getAttribute("aria-label") || "").trim().slice(0, 100),
        disabled: b.disabled
      })))
    });
  }
  await page.goto("/#/finance");
  await expect(page.locator("#view")).toContainText(role === "ERPAdmin" ? /access denied|cannot open that workspace/i : /Treasury accounts/i);
  evidence.financeDirectTitle = await page.locator("#page-title").innerText();
  evidence.financeDirectText = (await page.locator("#view").innerText()).slice(0, 350);
  const dir = path.resolve("artifacts/overnight/business-certification/browser");
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(path.join(dir, role + "-workspace.json"), JSON.stringify(evidence, null, 2));
  if (role === "ERPAdmin") await expect(page.locator("#view")).toContainText(/access denied|cannot open that workspace/i);
  else await expect(page.locator("#page-title")).toHaveText("Company accounts");
});

test("SUP-STK receives dated stock and confirms a count without requiring a lot",async({page,baseURL})=>{
 const role=process.env.LENSEE_CERT_ROLE
 test.skip(!role,'Isolated stack required')
 const port=Number(process.env.LENSEE_E2E_FRONTEND_PORT)
 expect(port).toBeTruthy()
 expect(baseURL).toBe('http://127.0.0.1:'+port)
 expect(process.env.LENSEE_E2E_API_URL).toBe('http://127.0.0.1:'+(port+1999))
 const {login,users,installApiBase,gotoRoute,selectOptionByText,makeRunData,ensureCoreData}=require('./support/helpers')
 await installApiBase(page)
 await login(page,role==='Admin'?users.admin:users.erpAdmin)
 const data=makeRunData('BOX')
 await ensureCoreData(page,data)
 await gotoRoute(page,'/supply')
 const $=selector=>page.locator(selector).first()
 const click=async selector=>{await expect($(selector)).toBeVisible();await $(selector).click()}
 const confirm=()=>click('[role="alertdialog"] [data-dialog-confirm]')
 await click('#supply-reset')
 await $('#supply-supplier').fill(data.runId+' Supplier')
 await $('#supply-invoice').fill(data.runId+'-INV')
 await selectOptionByText($('#supply-location'),/Roxy|Main/i)
 await $('.supply-line-search').fill(data.product)
 await click('.supply-line-row .op-line-search-result:not([disabled])')
 await expect($('.supply-line-sku')).not.toHaveValue('')
 await $('.supply-line-qty').fill('10')
 await $('.supply-line-expiry').fill(data.expiry)
 const [result]=await Promise.all([page.waitForResponse(r=>r.url().endsWith('/supply/shipments')&&r.request().method()==='POST',{timeout:12000}),click('#supply-form button[type="submit"]')])
 expect(result.status()).toBe(201)
 const shipment=await result.json()
 const evidenceDir=path.resolve('artifacts/overnight/business-certification/browser')
 fs.mkdirSync(evidenceDir,{recursive:true})
 fs.writeFileSync(path.join(evidenceDir,role+'-supply.json'),JSON.stringify({runId:data.runId,shipmentNumber:shipment.shipmentNumber}))
 await page.locator('#supply-rows tr').filter({hasText:shipment.shipmentNumber}).first().click()
 await click('#supply-confirm')
 await confirm()
 await click('#supply-start-receiving')
 await $('[data-supply-receipt-expiry]').fill(data.expiry)
 await $('[data-supply-receipt-quantity]').fill('10')
 await click('#supply-confirm-receiving')
 const [posted]=await Promise.all([
   page.waitForResponse(r=>r.url().includes('/receiving-sessions/')&&r.url().endsWith('/confirm')&&r.request().method()==='POST',{timeout:15000}),
   confirm()
 ])
 expect(posted.ok(), 'Receiving session confirmation HTTP '+posted.status()).toBeTruthy()
 await expect($('#notification-area')).toContainText(/receipt posted|received|posted/i)
 await expect($('#supply-confirm-receiving')).toHaveCount(0)
 await expect(page.locator('#supply-rows tr').filter({hasText:shipment.shipmentNumber})).toContainText(/Received/i)
 await gotoRoute(page,'/stocktakes')
 await expect($('#stocktake-count')).not.toContainText(/Loading/i)
 await selectOptionByText($('#stocktake-location'),/Roxy|Main/i)
 await $('#stocktake-notes').fill(data.runId)
 await click('#stocktake-create-form button[type="submit"]')
 await expect($('#notification-area')).toContainText(/Stocktake session opened/i)
 await $('.stocktake-line-search').fill(data.product)
 await click('[data-stocktake-sku-id]')
 await $('.stocktake-line-expiry').fill(data.expiry)
 await $('.stocktake-line-pack-count').fill('10')
 await $('.stocktake-line-piece-count').fill('0')
 const [saved]=await Promise.all([page.waitForResponse(r=>r.url().includes('/stocktakes/')&&['PUT','POST'].includes(r.request().method()),{timeout:12000}),click('#stocktake-lines-form button[type="submit"]')])
 expect(saved.ok()).toBeTruthy()
 await click('#stocktake-confirm')
 const [counted]=await Promise.all([page.waitForResponse(r=>r.url().includes('/stocktakes/')&&r.url().endsWith('/confirm')&&r.request().method()==='POST',{timeout:15000}),confirm()])
 expect(counted.ok()).toBeTruthy()
 await expect($('#stocktake-detail')).toContainText(/Confirmed/i)
 await gotoRoute(page,'/inventory')
 await $('#inventory-batches-section').scrollIntoViewIfNeeded()
 const row=page.locator('.inventory-batch-group-row').filter({hasText:data.product})
 await expect(row.locator('td').nth(3).locator('strong')).toHaveText('10')
})

for(const stage of ['Sale','Review','Resolve'])test('Recall'+stage+' live merchant expiry chain',async({page,baseURL})=>{
 const role=process.env.LENSEE_CERT_ROLE
 test.skip(!role||process.env.LENSEE_QA_STAGE!=='Recall'+stage,'Run one controlled recall stage at a time')
 const port=Number(process.env.LENSEE_E2E_FRONTEND_PORT)
 expect(port).toBeTruthy()
 expect(baseURL).toBe('http://127.0.0.1:'+port)
 expect(process.env.LENSEE_E2E_API_URL).toBe('http://127.0.0.1:'+(port+1999))
 const {login,users,installApiBase,gotoRoute,makeRunData,ensureCoreData,createOperationDraft,runLatestOperationAction,selectOptionByText}=require('./support/helpers')
 await installApiBase(page)
 await login(page,role==='Admin'?users.admin:users.erpAdmin)
 const state=path.resolve('artifacts/overnight/business-certification/browser',role+'-recall.json')
 if(stage==='Sale'){
   const data=makeRunData('EXP')
   const expiry=new Intl.DateTimeFormat('en-GB',{timeZone:'Africa/Cairo'}).format(new Date(Date.now()+120*86400000))
   await ensureCoreData(page,data)
   await gotoRoute(page,'/operations')
   const receipt=await createOperationDraft(page,{type:'InventoryReceipt',destinationText:/Roxy|Main/i,skuText:data.product,quantity:'10',expiry,supplier:data.runId+' Supplier',invoice:data.runId+'-INV'})
   await runLatestOperationAction(page,'InventoryReceipt',/Confirm/i,receipt.operationNumber)
   const sale=await createOperationDraft(page,{type:'WholesaleSale',skuText:data.product,quantity:'2',price:'125',expiry,merchantText:data.merchant,paymentMethod:'MerchantAccount',sourceText:/Roxy|Main/i})
   for(const action of [/Confirm/i,/Ship/i,/Receive/i,/Complete/i])await runLatestOperationAction(page,'WholesaleSale',action,sale.operationNumber)
   fs.writeFileSync(state,JSON.stringify({runId:data.runId,expiry,sale:sale.operationNumber}))
   return
 }
 const item=JSON.parse(fs.readFileSync(state))
 await gotoRoute(page,'/notifications')
 const row=page.locator('[data-merchant-recall-row]').filter({hasText:item.runId})
 await expect(row).toHaveCount(1)
 await expect(row.locator('td').nth(3)).toHaveText('6')
 if(stage==='Review'){
   await expect(row.locator('td').nth(5)).toHaveText('6')
   await row.locator('summary').click()
   await expect(row.locator('.merchant-history-sources')).toContainText(/6/)
   await row.locator('[data-recall-return]').click()
   await selectOptionByText(page.locator('[data-recall-location]'),/Roxy|Main/i)
   await page.locator('[data-recall-sku]').first().fill('3')
   const [res]=await Promise.all([page.waitForResponse(r=>r.url().endsWith('/return-draft')&&r.request().method()==='POST',{timeout:12000}),page.locator('.merchant-recall-dialog button[type=submit]').click()])
   expect(res.ok()).toBeTruthy()
   const draft=await res.json()
   expect(draft.operationNumber).toBeTruthy()
   await expect(page.locator('#operation-rows')).toBeVisible()
   fs.writeFileSync(state,JSON.stringify({...item,returned:draft.operationNumber}))
   const [approved]=await Promise.all([
     page.waitForResponse(r=>r.url().endsWith('/'+draft.operationId+'/confirm')&&r.request().method()==='POST',{timeout:18000}),
     runLatestOperationAction(page,'Return',/Confirm/i,draft.operationNumber)
   ])
   expect(approved.ok()).toBeTruthy()
 }else{
   await expect(row.locator('td').nth(4)).toHaveText('3')
   await expect(row.locator('td').nth(5)).toHaveText('3')
   await row.locator('[data-recall-no-stock]').click()
   await page.locator('.dialog-input').fill('QA checked with merchant. No remaining pieces on shelf.')
   await page.locator('.dialog-card button[type=submit]').click()
   const [closed]=await Promise.all([page.waitForResponse(r=>r.url().endsWith('/no-stock')&&r.request().method()==='POST'),page.locator('[data-dialog-confirm]').click()])
   expect(closed.ok()).toBeTruthy()
   await expect(row).toHaveCount(0)
   await page.reload()
   await expect(page.locator('#merchant-recall-count')).not.toContainText(/Loading/i)
   await expect(row).toHaveCount(0)
   await gotoRoute(page,'/reports')
   await expect(page.locator('#report-merchant-expiry-recalls')).toContainText(item.runId)
 }
})

