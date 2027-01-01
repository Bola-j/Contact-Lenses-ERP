const {test,expect}=require('@playwright/test')
const path=require('node:path')
const fs=require('node:fs')
test.use({trace:'off',video:'off',screenshot:'off'})
test('Reports register, analytical downloads and official documents',async({page,baseURL})=>{
 test.setTimeout(360000)
 const role=process.env.LENSEE_CERT_ROLE
 test.skip(!role,'Requires isolated QA stack')
 const port=Number(process.env.LENSEE_E2E_FRONTEND_PORT)
 expect(port).toBeTruthy()
 expect(baseURL).toBe('http://127.0.0.1:'+port)
 const {login,users,installApiBase,gotoRoute}=require('./support/helpers')
 await installApiBase(page)
 await login(page,role==='Admin'?users.admin:users.erpAdmin)
 await gotoRoute(page,'/reports')
 await expect(page.locator('[data-download-report="stock"]').first()).toBeVisible()
 const dir=path.join(process.env.TEMP,'exports')
 fs.mkdirSync(dir,{recursive:true})
 const records=[]
 async function save(button,key,reference='',language='en',groupingLevel=null){
   const grouping=page.locator('[data-report-grouping="'+key+'"]')
   if(groupingLevel&&await grouping.count())await grouping.selectOption(groupingLevel)
   const format=(await button.getAttribute('data-export-format')).toLowerCase()
   expect(key).toMatch(/^[a-z-]+$/)
   expect(['csv','xlsx','pdf']).toContain(format)
   const record={key,format,reference,language,groupingLevel,status:'FAIL'}
   records.push(record)
   try{
     const download=page.waitForEvent('download',{timeout:12000})
     await button.click({timeout:6000})
     const promptedGrouping=page.locator('[role="alertdialog"] [data-dialog-value]')
     if(await promptedGrouping.count()){
       await promptedGrouping.selectOption(groupingLevel||'skuBatch')
       await page.locator('[role="alertdialog"] [data-dialog-confirm]').click()
     }
     const file=await download
     expect(file.suggestedFilename().toLowerCase()).toMatch(new RegExp('[.]'+format+'$'))
     await file.saveAs(path.join(dir,key+'-'+language+'-'+(groupingLevel||'none')+'.'+format))
     record.status='DOWNLOADED'
   }catch(e){record.error=e.name}
   fs.writeFileSync(path.join(dir,'index.json'),JSON.stringify(records,null,2))
 }
 const buttons=page.locator('[data-download-report]')
 expect(await buttons.count()).toBeGreaterThanOrEqual(18)
 const groupingLevels=['product','productBatch','sku','skuBatch']
 for(const language of ['en','ar','bi']){
   await page.locator('input[name="report-export-language"][value="'+language+'"]').check()
   for(const b of await page.locator('[data-download-report]').all()){
     const key=await b.getAttribute('data-download-report')
     const grouping=page.locator('[data-report-grouping="'+key+'"]')
     const levels=await grouping.count()?groupingLevels:[null]
     for(const level of levels){
       if(level)await grouping.selectOption(level)
       await save(b,key,'',language,level)
     }
   }
 }
 const terms={'operation-bill':'OP','merchant-statement':'Merchant','cash-receipt':'PAY','payment-receipt':'PAY','supply-landed-cost':'SUP','stocktake-summary':'Confirmed'}
 for(const [key,term] of Object.entries(terms)){
   const picker=page.locator('[data-report-picker="'+key+'"]')
   if(!await picker.count()){records.push({key,status:'BLOCKED',reason:'No picker'});continue}
   await picker.fill(term)
   const option=page.locator('#report-picker-'+key+'-results [data-report-picker-value]').first()
   if(!await option.isVisible()){records.push({key,status:'BLOCKED',reason:'No matching source for '+term});continue}
   const reference=(await option.innerText()).split(' / ')[0]
   if(key==='stocktake-summary')expect.soft(reference).toMatch(/Roxy|Main/i)
   await option.click()
   const grouping=page.locator('[data-report-grouping="'+key+'"]')
   const levels=await grouping.count()?groupingLevels:[null]
   for(const language of ['en','ar','bi']){
     await page.locator('input[name="report-export-language"][value="'+language+'"]').check()
     for(const level of levels){
       if(level)await grouping.selectOption(level)
       for(const b of await page.locator('[data-pdf-report="'+key+'"]').all())await save(b,key,reference,language,level)
     }
   }
 }
 fs.writeFileSync(path.join(dir,'index.json'),JSON.stringify(records,null,2))
 expect(records).toHaveLength(252)
 expect(records.filter(r=>r.status==='FAIL')).toEqual([])
 expect(records.filter(r=>r.status==='BLOCKED')).toEqual([])
})
