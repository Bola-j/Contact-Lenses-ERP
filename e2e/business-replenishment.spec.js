const {test,expect}=require('@playwright/test')
const fs=require('node:fs')
const path=require('node:path')
test.use({trace:'off',video:'off',screenshot:'off'})
test('manual replenishment remains usable with missing catalog references',async({page,baseURL})=>{
  const role=process.env.LENSEE_CERT_ROLE
  test.skip(!role,'Requires isolated QA stack')
  const port={Admin:54001,ERPAdmin:54002}[role]
  expect(port).toBeTruthy()
  expect(baseURL).toBe('http://127.0.0.1:'+port)
  const {login,users,installApiBase,gotoRoute}=require('./support/helpers')
  await installApiBase(page)
  await login(page,role==='Admin'?users.admin:users.erpAdmin)
  await gotoRoute(page,'/inventory')
  const button=page.locator('#reserve-replenishment')
  await expect(button).toBeVisible()
  const [response]=await Promise.all([
    page.waitForResponse(r=>r.url().includes('/replenishment/daily-reset')&&r.request().method()==='POST'),
    button.click()
  ])
  expect(response.ok()).toBeTruthy()
  const result=await response.json()
  expect(result.unfilledPacks).toBeGreaterThanOrEqual(0)
  await expect(page.locator('#notification-area')).toContainText(/replenishment/i)
  await expect(button).toBeEnabled()
  fs.writeFileSync(path.join(process.env.TEMP,'replenishment-result.json'),JSON.stringify({
    role,status:response.status(),createdOperations:result.createdOperations,unfilledPacks:result.unfilledPacks
  },null,2))
})
