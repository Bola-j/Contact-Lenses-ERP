const {test,expect}=require('@playwright/test')
const fs=require('node:fs')
const path=require('node:path')

test.use({trace:'off',video:'off',screenshot:'off'})
test('official and analytical documents export in English Arabic and bilingual',async({page,baseURL})=>{
  test.setTimeout(180000)
  const role=process.env.LENSEE_CERT_ROLE
  test.skip(!role,'Requires isolated QA stack')
  const port=Number(process.env.LENSEE_E2E_FRONTEND_PORT)
  expect(port).toBeTruthy()
  expect(baseURL).toBe('http://127.0.0.1:'+port)
  const {login,users,installApiBase,gotoRoute}=require('./support/helpers')
  await installApiBase(page)
  await login(page,role==='Admin'?users.admin:users.erpAdmin)
  const recallFixture=JSON.parse(fs.readFileSync(path.resolve('artifacts/overnight/business-certification/browser',role+'-recall.json'),'utf8'))
  expect(recallFixture.runId).toBeTruthy()
  await gotoRoute(page,'/notifications')
  await page.locator('#merchant-recall-scan').click()
  await expect(page.locator('#merchant-recall-rows')).toContainText(recallFixture.runId,{timeout:30000})
  await gotoRoute(page,'/reports')
  await expect(page.locator('#report-operations table').first()).toBeVisible()
  const fixture=JSON.parse(fs.readFileSync(path.resolve('artifacts/overnight/business-certification/browser',role+'-recall.json'),'utf8'))
  expect(fixture.sale).toBeTruthy()
  const supplyFixture=JSON.parse(fs.readFileSync(path.resolve('artifacts/overnight/business-certification/browser',role+'-supply.json'),'utf8'))
  expect(supplyFixture.shipmentNumber).toBeTruthy()
  await expect(page.locator('#report-operations')).toContainText(fixture.sale,{timeout:30000})
  const dir=path.join(process.env.TEMP,'languages')
  fs.mkdirSync(dir,{recursive:true})
  for(const [key,term] of [['operation-bill',fixture.sale],['supply-landed-cost',supplyFixture.shipmentNumber],['stocktake-summary','Confirmed']]){
    const picker=page.locator('[data-report-picker="'+key+'"]')
    const option=page.locator('#report-picker-'+key+'-results [data-report-picker-value]').first()
    await expect.poll(async()=>{
      await picker.fill('')
      await picker.fill(term)
      return await option.count()
    },{timeout:30000,intervals:[250,500,1000]}).toBeGreaterThan(0)
    await expect(option).toBeVisible()
    await option.click()
    const grouping=page.locator('[data-report-grouping="'+key+'"]')
    if(await grouping.count())await grouping.selectOption('skuBatch')
    for(const language of ['en','ar','bi']){
      await page.locator('input[name="report-export-language"][value="'+language+'"]').check()
      for(const format of ['pdf','xlsx']){
        const button=page.locator('[data-pdf-report="'+key+'"][data-export-format="'+format+'"]').first()
        const downloadPromise=page.waitForEvent('download')
        await button.click()
        const dialogValue=page.locator('[role="alertdialog"] [data-dialog-value]')
        if(await dialogValue.count()){
          await dialogValue.selectOption('skuBatch')
          await page.locator('[role="alertdialog"] [data-dialog-confirm]').click()
        }
        const download=await downloadPromise
        const extension=download.suggestedFilename().split('.').pop()
        expect(extension).toMatch(/^(pdf|xlsx)$/i)
        await download.saveAs(path.join(dir,language+'-'+key+'-'+format+'.'+extension))
        await expect(page.locator('#report-export-status')).toContainText(/downloaded/i)
      }
    }
  }
  for(const language of ['en','ar','bi']){
    await page.locator('input[name="report-export-language"][value="'+language+'"]').check()
    await page.locator('[data-report-grouping="stock"]').selectOption('skuBatch')
    await page.locator('[data-report-grouping="merchant-expiry-recalls"]').selectOption('skuBatch')
    for(const [key,format] of [['stock','pdf'],['stock','xlsx'],['financial-summary','pdf'],['financial-summary','xlsx'],['merchant-expiry-recalls','csv'],['merchant-expiry-recalls','pdf'],['merchant-expiry-recalls','xlsx']]){
      const button=page.locator('[data-download-report="'+key+'"][data-export-format="'+format+'"]').first()
      const downloadPromise=page.waitForEvent('download')
      await button.click()
      const dialogValue=page.locator('[role="alertdialog"] [data-dialog-value]')
      if(await dialogValue.count()){
        await dialogValue.selectOption('skuBatch')
        await page.locator('[role="alertdialog"] [data-dialog-confirm]').click()
      }
      const download=await downloadPromise
      const extension=download.suggestedFilename().split('.').pop()
      expect(extension).toMatch(/^(csv|pdf|xlsx)$/i)
      await download.saveAs(path.join(dir,language+'-'+key+'.'+extension))
    }
  }
})
