const {test,expect}=require('@playwright/test')
const fs=require('node:fs')
const path=require('node:path')
test.use({trace:'off',video:'off',screenshot:'off'})
test('Finance visible access and direct authorization',async({page,baseURL})=>{
  const role=process.env.LENSEE_CERT_ROLE
  test.skip(!role,'Requires isolated QA stack')
  const port={Admin:54001,ERPAdmin:54002}[role]
  expect(port).toBeTruthy()
  expect(baseURL).toBe('http://127.0.0.1:'+port)
  const {login,users,installApiBase,apiRequest}=require('./support/helpers')
  await installApiBase(page)
  await login(page,role==='Admin'?users.admin:users.erpAdmin)
  if(role==='Admin'){
    await page.locator('#nav a[href="#/finance"]').click()
    await expect(page.locator('#page-title')).toHaveText('Company accounts')
  }else{
    await expect(page.locator('#nav a[href="#/finance"]')).toHaveCount(0)
    await page.goto('/#/finance')
    await expect(page.locator('#view')).toContainText(/access denied|cannot open that workspace/i)
  }
  const results=[]
  for(const route of ['overview','daily-metrics','accounts','balances','ledger','reconciliation','opening-balances','expenses','withdrawals','categories','transfers']){
    const response=await apiRequest(page,'GET','/api/v1/finance/'+route)
    const status=response.status()
    expect(status,route).toBe(role==='Admin'?200:403)
    results.push({method:'GET',route,status})
  }
  const invalid=await apiRequest(page,'POST','/api/v1/finance/accounts',{name:'',type:'InvalidQAType'})
  expect(invalid.status()).toBe(role==='Admin'?400:403)
  results.push({method:'POST',route:'accounts invalid input',status:invalid.status()})
  fs.writeFileSync(path.join(process.env.TEMP,'finance-permissions.json'),JSON.stringify({role,results},null,2))
})
