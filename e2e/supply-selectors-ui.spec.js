const { test, expect } = require("@playwright/test");

test("Supply attributes resolve a SKU and clear stale selections", async ({ page }) => {
  const productId = "11111111-1111-1111-1111-111111111111";
  const firstSkuId = "22222222-2222-2222-2222-222222222222";
  const secondSkuId = "33333333-3333-3333-3333-333333333333";
  const skus = [
    { id: firstSkuId, productId, productName: "Vision Plus", brandName: "Meridian", productType: "Lens", skuCode: "VP-BL-100-VIAL", powerSign: "+", powerValue: 1, colorName: "Blue", size: "Vial" },
    { id: secondSkuId, productId, productName: "Vision Plus", brandName: "Meridian", productType: "Lens", skuCode: "VP-BL-100-BOX", powerSign: "+", powerValue: 1, colorName: "Blue", size: "Box" }
  ];
  let postedShipment = null;
  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const json = (body) => route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "supply-selector-test", user: { userId: productId, username: "admin", fullName: "Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/inventory/locations") return json([{ id: "44444444-4444-4444-4444-444444444444", name: "Main warehouse", locationType: "MainWarehouse", isActive: true }]);
    if (url.pathname === "/api/v1/catalog/products") return json({ items: [{ id: productId, name: "Vision Plus", brandName: "Meridian", productType: "Lens" }], totalCount: 1 });
    if (url.pathname === "/api/v1/catalog/skus") return json({ items: skus, totalCount: skus.length });
    if (url.pathname === "/api/v1/supply/shipments") {
      if (route.request().method() === "POST") {
        postedShipment = route.request().postDataJSON();
        return json({ id: "55555555-5555-5555-5555-555555555555" });
      }
      return json({ items: [], totalCount: 0, page: 1, pageSize: 25, totalPages: 1 });
    }
    if (url.pathname.startsWith("/api/")) return json({});
    return route.continue();
  });

  await page.goto("/en/#/supply", { waitUntil: "domcontentloaded" });
  const line = page.locator(".supply-line-row").first();
  await expect(line.locator(".supply-line-product option")).toHaveCount(2);
  await line.locator(".supply-line-product").selectOption(productId);
  await line.locator(".supply-line-power").selectOption("+1.00");
  await line.locator(".supply-line-color").selectOption("Blue");
  await line.locator(".supply-line-size").selectOption("Vial");
  await expect(line.locator(".supply-line-sku")).toHaveValue(firstSkuId);
  await line.locator(".supply-line-size").selectOption("Box");
  await expect(line.locator(".supply-line-sku")).toHaveValue(secondSkuId);
  await line.locator(".supply-line-product").selectOption("");
  await expect(line.locator(".supply-line-sku")).toHaveValue("");
  await line.locator(".supply-line-search").fill("Vision Plus");
  await line.locator(".op-line-search-result").first().click();
  await expect(line.locator(".supply-line-sku")).toHaveValue(firstSkuId);
  await expect(line.locator(".supply-line-product")).toHaveValue(productId);
  await expect(line.locator(".supply-line-size")).toHaveValue("Vial");
  await expect(page.locator(".stock-supply-workspace .supply-form-card")).toHaveCSS("border-top-width", "4px");
  await page.screenshot({ path: "artifacts/design-proposals/supply-implemented.png", fullPage: true });
  await page.locator("#supply-supplier").fill("Meridian Medical");
  await line.locator(".supply-line-expiry").fill("01/06/2031");
  await page.locator("#supply-form button[type='submit']").click();
  await expect.poll(() => postedShipment?.lines?.[0]?.skuId).toBe(firstSkuId);
  expect(postedShipment.lines[0].expiryDate).toBe("01/06/2031");
});

test("stock workspace sections render their scoped visual boundaries", async ({ page }) => {
  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const json = (body) => route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "stock-visual-test", user: { userId: "11111111-1111-1111-1111-111111111111", username: "admin", fullName: "Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/inventory/locations") return json([]);
    if (url.pathname === "/api/v1/catalog/products" || url.pathname === "/api/v1/catalog/skus" || url.pathname === "/api/v1/stocktakes") return json({ items: [], totalCount: 0, page: 1, pageSize: 50 });
    if (url.pathname.startsWith("/api/")) return json({ items: [], totalCount: 0, page: 1, pageSize: 50 });
    return route.continue();
  });
  for (const [route, selector] of [["catalog", ".stock-catalog-layout"], ["inventory", ".stock-inventory-layout"], ["stocktakes", ".stock-stocktake-layout"]]) {
    await page.goto(`/en/#/${route}`, { waitUntil: "domcontentloaded" });
    await expect(page.locator(selector)).toBeVisible();
    await expect(page.locator(`${selector} .band`).first()).toHaveCSS("border-radius", "10px");
    await page.screenshot({ path: `artifacts/design-proposals/${route}-implemented.png`, fullPage: true });
  }
});
