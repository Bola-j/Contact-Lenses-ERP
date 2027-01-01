const { test, expect } = require("@playwright/test");

async function openReportsForRole(page, role) {
  const auth = { accessToken: "test-token", user: { userId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", role, locationId: null } };
  let signedIn = false;
  await page.route("**/api/v1/**", async (route) => {
    const path = new URL(route.request().url()).pathname;
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (path === "/api/v1/auth/refresh") return signedIn ? json(auth) : json({ title: "Unauthorized" }, 401);
    if (path === "/api/v1/auth/login") { signedIn = true; return json(auth); }
    if (path === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (path === "/api/v1/reports/catalog") return json([
      { key: "financial-summary", formats: ["pdf", "excel"], languages: ["en", "ar", "bi"] },
      { key: "stock", formats: ["csv", "excel", "pdf"], languages: ["en", "ar", "bi"], groupingLevels: ["product", "productBatch", "sku", "skuBatch"] }
    ]);
    if (path === "/api/v1/reports/financial-summary") return json({ totalSales: 0, actualCollected: 0, remainingReceivable: 0 });
    if (path === "/api/v1/reports/stock") return json({
      items: [{
        locationName: "Main", skuCode: "SKU-TEST-01", productName: "Report sample product", availableQty: 6,
        items: [
          { productId: "product-1", productName: "Report sample product", skuId: "sku-1", skuCode: "SKU-TEST-01", lotNumber: "PRIVATE-LOT-987", expiryDate: "2028-01-31", locationId: "location-1", locationName: "Main", isBatchDetail: false, physicalPieces: 6, physicalPiecesComplete: true, boxes: 1, bonusQuantity: 0, loosePieces: 0, availablePieces: 6, reservedPieces: 0, quarantinedPieces: 0, costTotal: 60, actualUnitCost: 10, costUnit: "Piece", costLayerId: "receipt-1" },
          { productId: "product-1", productName: "Report sample product", skuId: "sku-1", skuCode: "SKU-TEST-01", lotNumber: "PRIVATE-LOT-987", expiryDate: "2028-01-31", locationId: "location-1", locationName: "Main", isBatchDetail: true, physicalPieces: 6, physicalPiecesComplete: true, boxes: 1, bonusQuantity: 0, loosePieces: 0, availablePieces: 6, reservedPieces: 0, quarantinedPieces: 0, costTotal: 60, actualUnitCost: 10, costUnit: "Piece", costLayerId: "receipt-1" },
          { productId: "product-1", productName: "Report sample product", skuId: "sku-1", skuCode: "SKU-TEST-01", lotNumber: "PRIVATE-LOT-987", expiryDate: "2028-01-31", locationId: "location-2", locationName: "South", isBatchDetail: false, physicalPieces: 8, physicalPiecesComplete: true, boxes: 1, bonusQuantity: 0, loosePieces: 0, availablePieces: 8, reservedPieces: 0, quarantinedPieces: 0, costTotal: 80, actualUnitCost: 10, costUnit: "Piece", costLayerId: "receipt-1" },
          { productId: "product-1", productName: "Report sample product", skuId: "sku-1", skuCode: "SKU-TEST-01", lotNumber: "PRIVATE-LOT-987", expiryDate: "2028-01-31", locationId: "location-2", locationName: "South", isBatchDetail: true, physicalPieces: 8, physicalPiecesComplete: true, boxes: 1, bonusQuantity: 0, loosePieces: 0, availablePieces: 8, reservedPieces: 0, quarantinedPieces: 0, costTotal: 80, actualUnitCost: 10, costUnit: "Piece", costLayerId: "receipt-1" }
        ]
      }], page: 1, totalPages: 1
    });
    if (path === "/api/v1/reports/exports") return json({ items: [] });
    return json({ items: [] });
  });

  await page.goto("/#/login");
  await page.locator("#username").fill("report-access-test");
  await page.locator("#password").fill("test-only");
  await page.locator("#login-submit").click();
  await expect(page).toHaveURL(/#\/dashboard/);
  await page.goto("/#/reports");
  await expect(page.locator("#view")).toBeVisible();
}

test("financial summary export row is visible only to Admin and CLevel", async ({ browser, baseURL }) => {
  const adminPage = await browser.newPage();
  await adminPage.goto(baseURL);
  await openReportsForRole(adminPage, "Admin");
  const row = adminPage.locator('[data-report-key="financial-summary"]');
  await expect(row).toBeVisible();
  await expect(row.locator('[data-download-report="financial-summary"][data-export-format="pdf"]')).toBeVisible();
  await expect(row.locator('[data-download-report="financial-summary"][data-export-format="excel"]')).toBeVisible();

  const erpAdminPage = await browser.newPage();
  await erpAdminPage.goto(baseURL);
  await openReportsForRole(erpAdminPage, "ERPAdmin");
  await expect(erpAdminPage.locator('[data-report-key="financial-summary"]')).toHaveCount(0);
  const cLevelPage = await browser.newPage();
  await cLevelPage.goto(baseURL);
  await openReportsForRole(cLevelPage, "CLevel");
  await expect(cLevelPage.locator('[data-report-key="financial-summary"]')).toBeVisible();
  await adminPage.close();
  await erpAdminPage.close();
  await cLevelPage.close();
});

test("Reports exposes the four item grouping levels without lot-number fields", async ({ browser, baseURL }) => {
  const page = await browser.newPage();
  await page.goto(baseURL);
  await openReportsForRole(page, "Admin");
  const grouping = page.locator('[data-report-grouping="stock"]');
  await expect(grouping).toBeVisible();
  await expect(grouping.locator("option")).toHaveCount(5);
  const preview = page.locator("#report-stock");
  await expect(preview.locator("table")).toBeVisible();
  for (const level of ["product", "productBatch", "sku", "skuBatch"]) {
    await grouping.selectOption(level);
    await expect(preview.locator("tbody")).toContainText("Report sample product");
    await expect(preview.locator("tbody tr")).toHaveCount(2);
    await expect(preview).not.toContainText("PRIVATE-LOT-987");
    const headers = (await preview.locator("thead").innerText()).toLowerCase();
    expect(headers).not.toMatch(/lot\s*(number|no\.?|#)/i);
    expect(headers.indexOf("stock location")).toBeLessThan(headers.indexOf("product"));
    expect(headers.includes("sku")).toBe(["sku", "skuBatch"].includes(level));
    expect(headers.includes("expiry")).toBe(["productBatch", "skuBatch"].includes(level));
  }
  await page.close();
});

test("Arabic Stock preview isolates the SKU reference in its own cell", async ({ browser, baseURL }) => {
  const page = await browser.newPage();
  await page.goto(baseURL);
  await openReportsForRole(page, "Admin");
  await page.goto("/ar/#/reports");
  const grouping = page.locator('[data-report-grouping="stock"]');
  await grouping.selectOption("sku");
  const skuCell = page.locator("#report-stock tbody tr").first().locator("td").nth(2);
  await expect(skuCell.locator('bdi[dir="ltr"]')).toContainText("SKU-TEST-01");
  await page.close();
});
