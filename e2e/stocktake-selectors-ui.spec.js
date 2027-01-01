const { test, expect } = require("@playwright/test");

test("Stocktake dropdowns and search resolve the saved draft SKU", async ({ page }) => {
  const productId = "11111111-1111-1111-1111-111111111111";
  const firstSkuId = "22222222-2222-2222-2222-222222222222";
  const secondSkuId = "33333333-3333-3333-3333-333333333333";
  const sessionId = "44444444-4444-4444-4444-444444444444";
  const locationId = "55555555-5555-5555-5555-555555555555";
  const skus = [
    { id: firstSkuId, productId, productName: "Vision Plus", brandName: "Meridian", productType: "Lens", skuCode: "VP-BL-100-VIAL", powerSign: "+", powerValue: 1, colorName: "Blue", size: "Vial" },
    { id: secondSkuId, productId, productName: "Vision Plus", brandName: "Meridian", productType: "Lens", skuCode: "VP-BL-100-BOX", powerSign: "+", powerValue: 1, colorName: "Blue", size: "Box" }
  ];
  let savedLines = [];
  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const json = (body) => route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "stocktake-selector-test", user: { userId: productId, username: "admin", fullName: "Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/inventory/locations") return json([{ id: locationId, name: "Main warehouse", locationType: "MainWarehouse", isActive: true }]);
    if (url.pathname === "/api/v1/catalog/products") return json({ items: [{ id: productId, name: "Vision Plus", brandName: "Meridian", productType: "Lens" }], totalCount: 1 });
    if (url.pathname === "/api/v1/catalog/skus") return json({ items: skus, totalCount: 2 });
    if (url.pathname === "/api/v1/stocktakes") return json({ items: [{ id: sessionId, locationId, status: "Draft", productsCounted: savedLines.length, totalDiscrepancyUnits: 0, createdAt: "2026-12-07T08:00:00Z" }], totalCount: 1 });
    if (url.pathname === `/api/v1/stocktakes/${sessionId}/lines` && route.request().method() === "PUT") {
      savedLines = route.request().postDataJSON().lines;
      return json({});
    }
    if (url.pathname === `/api/v1/stocktakes/${sessionId}`) return json({ id: sessionId, locationId, status: "Draft", notes: "", createdAt: "2026-12-07T08:00:00Z", sessionDate: "2026-12-07T08:00:00Z", lines: savedLines });
    if (url.pathname.startsWith("/api/")) return json({ items: [], totalCount: 0 });
    return route.continue();
  });

  await page.goto("/en/#/stocktakes", { waitUntil: "domcontentloaded" });
  await page.locator("[data-stocktake-detail]").click();
  await expect(page.locator("#stocktake-detail h2")).toContainText("Stocktake session");
  await expect(page.locator("#stocktake-detail h2")).not.toContainText("STK-");
  let line = page.locator(".stocktake-line-row").first();
  await line.locator(".stocktake-line-product").selectOption(productId);
  await line.locator(".stocktake-line-power").selectOption("+1.00");
  await line.locator(".stocktake-line-color").selectOption("Blue");
  await line.locator(".stocktake-line-size").selectOption("Box");
  await expect(line.locator(".stocktake-line-sku")).toHaveValue(secondSkuId);
  await line.locator(".stocktake-line-product").selectOption("");
  await expect(line.locator(".stocktake-line-sku")).toHaveValue("");
  await line.locator(".stocktake-line-search").fill("Vision Plus");
  await line.locator("[data-stocktake-sku-id]").first().click();
  await expect(line.locator(".stocktake-line-sku")).toHaveValue(firstSkuId);
  await expect(line.locator(".stocktake-line-size")).toHaveValue("Vial");
  await line.locator(".stocktake-line-pack-count").fill("4");
  await line.locator(".stocktake-line-piece-count").fill("2");
  await line.locator(".stocktake-line-expiry").fill("31/12/2026");
  await page.locator("#stocktake-lines-form button[type='submit']").click();
  await expect.poll(() => savedLines[0]?.skuId).toBe(firstSkuId);
  await expect(page.locator("#stocktake-detail .table-wrap").first()).toContainText("VP-BL-100-VIAL");
  expect(savedLines[0].physicalPackCount).toBe(4);
  expect(savedLines[0].physicalPieceCount).toBe(2);
  line = page.locator(".stocktake-line-row").first();
  await expect(line.locator(".stocktake-line-product")).toHaveValue(productId);
  await expect(line.locator(".stocktake-line-size")).toHaveValue("Vial");
  await expect(line.locator(".stocktake-line-sku")).toHaveValue(firstSkuId);
  await expect(page.locator("#stocktake-rows")).toContainText("Stocktake session");
  await expect(page.locator("#stocktake-rows")).toContainText("Main warehouse");
  await expect(page.locator("#stocktake-rows")).not.toContainText("STK-");
  await expect(line).toHaveCSS("border-radius", "10px");
  await page.goto("/ar/#/stocktakes", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#stocktake-rows")).toContainText("جلسة جرد");
  await expect(page.locator("#stocktake-rows")).not.toContainText("STK-");
  await page.screenshot({ path: "artifacts/design-proposals/stocktake-session-friendly-label.png", fullPage: true });
});
