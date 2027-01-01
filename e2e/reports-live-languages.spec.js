const { test, expect } = require("@playwright/test");
const fs = require("node:fs");
const path = require("node:path");
const { installApiBase, login, users, gotoRoute } = require("./support/helpers");

test("live Arabic and bilingual Stock and Financial Summary exports download", async ({ page }) => {
  test.setTimeout(180_000);
  await installApiBase(page);
  await login(page, users.admin);
  await gotoRoute(page, "/reports");
  await expect(page.locator("#view")).toBeVisible();

  await page.locator('[data-report-grouping="stock"]').selectOption("skuBatch");
  const outDir = path.join(process.env.TEMP, "report-language-exports");
  fs.mkdirSync(outDir, { recursive: true });
  for (const language of ["ar", "bi"]) {
    await page.locator(`input[name="report-export-language"][value="${language}"]`).check();
    for (const [key, button] of [
      ["stock-pdf", page.locator('[data-download-report="stock"][data-export-format="pdf"]')],
      ["stock-xlsx", page.locator('[data-download-report="stock"][data-export-format="xlsx"]')],
      ["financial-summary-pdf", page.locator('[data-download-report="financial-summary"][data-export-format="pdf"]')],
      ["financial-summary-xlsx", page.locator('[data-download-report="financial-summary"][data-export-format="xlsx"]')]
    ]) {
      const downloadPromise = page.waitForEvent("download");
      await button.click();
      const dialogValue = page.locator('[role="alertdialog"] [data-dialog-value]');
      if (await dialogValue.count()) {
        await dialogValue.selectOption("skuBatch");
        await page.locator('[role="alertdialog"] [data-dialog-confirm]').click();
      }
      const download = await downloadPromise;
      expect(download.suggestedFilename()).toMatch(/\.(pdf|xlsx)$/i);
      await download.saveAs(path.join(outDir, `${language}-${key}.${download.suggestedFilename().split(".").pop()}`));
    }
  }
});
