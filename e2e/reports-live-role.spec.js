const { test, expect } = require("@playwright/test");
const fs = require("node:fs");
const path = require("node:path");
const { installApiBase, login, users, gotoRoute } = require("./support/helpers");

test("live role can export every Stock level with location as the outer group", async ({ page }) => {
  test.setTimeout(90_000);
  const role = process.env.LENSEE_CERT_ROLE || "ERPAdmin";
  expect(["Admin", "ERPAdmin", "CLevel"]).toContain(role);
  await installApiBase(page);
  await login(page, role === "Admin" ? users.admin : role === "CLevel" ? users.clevel : users.erpAdmin);
  await gotoRoute(page, "/reports");

  const financial = page.locator('[data-report-key="financial-summary"]');
  if (role === "Admin" || role === "CLevel") await expect(financial).toBeVisible();
  else await expect(financial).toHaveCount(0);
  const grouping = page.locator('[data-report-grouping="stock"]');
  await expect(grouping).toBeVisible();
  const exportButton = page.locator('[data-download-report="stock"][data-export-format="csv"]');
  await expect(exportButton).toBeVisible();

  const outDir = path.join(process.env.TEMP, `${role.toLowerCase()}-report-level-exports`);
  fs.mkdirSync(outDir, { recursive: true });
  for (const level of ["product", "productBatch", "sku", "skuBatch"]) {
    await grouping.selectOption(level);
    const downloadPromise = page.waitForEvent("download");
    await exportButton.click();
    const download = await downloadPromise;
    const file = path.join(outDir, `${level}.csv`);
    await download.saveAs(file);
    const content = fs.readFileSync(file, "utf8");
    expect(content).toMatch(/Location,Product|"Location","Product"/);
    expect(content).not.toMatch(/\blot\s*(?:number|no\.?|#)?\b/i);
    if (["sku", "skuBatch"].includes(level)) expect(content).toMatch(/SKU/);
    if (level === "skuBatch") expect(content).not.toMatch(/Average cost per piece/);
  }
  if (role === "Admin") {
    await page.goto("/ar/#/reports");
    await page.locator('[data-report-grouping="stock"]').selectOption("sku");
    await expect(page.locator("#report-stock thead th").first()).toHaveText("موقع المخزون");
    await expect(page.locator("#report-stock tbody tr").first().locator("td").nth(2).locator('bdi[dir="ltr"]')).toBeVisible();
  }
});
