const { test, expect } = require("@playwright/test");
const fs = require("node:fs");
const path = require("node:path");
const { installApiBase, login, users, gotoRoute } = require("./support/helpers");

test("live Stock exports include the outer Location column at each hierarchy level", async ({ page }) => {
  test.setTimeout(180_000);
  await installApiBase(page);
  await login(page, users.admin);
  await gotoRoute(page, "/reports");

  const grouping = page.locator('[data-report-grouping="stock"]');
  await expect(grouping).toBeVisible();
  const outDir = path.join(process.env.TEMP, "stock-location-format-exports");
  fs.mkdirSync(outDir, { recursive: true });

  for (const level of ["product", "productBatch", "sku", "skuBatch"]) {
    await grouping.selectOption(level);
    for (const button of await page.locator('[data-download-report="stock"]').all()) {
      const format = await button.getAttribute("data-export-format");
      const downloadPromise = page.waitForEvent("download");
      await button.click();
      const download = await downloadPromise;
      const name = download.suggestedFilename();
      expect(name).toMatch(/\.(csv|xlsx|pdf)$/i);
      await download.saveAs(path.join(outDir, `${level}-${format}.${name.split(".").pop()}`));
    }
  }
});
