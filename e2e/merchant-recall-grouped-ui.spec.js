const { test, expect } = require("@playwright/test");

test("grouped merchant recall shows SKU balances and sends a per-SKU return", async ({ page }) => {
  const merchantId = "11111111-1111-1111-1111-111111111111";
  const productId = "22222222-2222-2222-2222-222222222222";
  const recallId = "33333333-3333-3333-3333-333333333333";
  const skuA = "44444444-4444-4444-4444-444444444444";
  const skuB = "55555555-5555-5555-5555-555555555555";
  const locationId = "66666666-6666-6666-6666-666666666666";
  const submitted = [];
  const catalogPages = [];
  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "recall-ui-test", user: { userId: merchantId, username: "admin", fullName: "Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/merchant-expiry-recalls") return json([{ id: recallId, merchantId, merchantName: "North Optics", productId, productName: "Vision Plus", expiryDate: "2027-03-01", daysToExpiry: 90, status: "Active", soldPhysicalPieces: 10, returnedPhysicalPieces: 2, remainingPhysicalPieces: 8, skuBalances: [{ skuId: skuA, skuCode: "VP-A", soldPhysicalPieces: 10, returnedPhysicalPieces: 2, remainingPhysicalPieces: 8 }, { skuId: skuB, skuCode: "VP-B", soldPhysicalPieces: 0, returnedPhysicalPieces: 0, remainingPhysicalPieces: 0, hasLegacyUnitUnknown: true }] }]);
    if (url.pathname === "/api/v1/inventory/locations") return json([{ id: locationId, name: "Main Warehouse", isActive: true }]);
    if (url.pathname === "/api/v1/catalog/skus") {
      const pageNumber = Number(url.searchParams.get("page"));
      catalogPages.push(pageNumber);
      if (pageNumber === 1) {
        const items = Array.from({ length: 100 }, (_, index) => ({ id: index === 0 ? skuA : `88888888-8888-8888-8888-${String(index).padStart(12, "0")}`, productId, skuCode: index === 0 ? "VP-A" : `VP-${String(index).padStart(3, "0")}` }));
        return json({ items, totalCount: 101, page: pageNumber, totalPages: 2 });
      }
      return json({ items: [{ id: skuB, productId, skuCode: "VP-B" }], totalCount: 101, page: pageNumber, totalPages: 2 });
    }
    if (url.pathname === `/api/v1/merchant-expiry-recalls/${recallId}/return-draft`) { submitted.push(route.request().postDataJSON()); return json({ operationId: recallId, operationNumber: "OP-RECALL", status: "Draft" }, 201); }
    if (url.pathname.startsWith("/api/")) return json({ items: [], totalCount: 0 });
    return route.continue();
  });

  await page.goto("/en/#/notifications", { waitUntil: "domcontentloaded" });
  const row = page.locator(`[data-merchant-recall-row="${recallId}"]`);
  await expect(row).toContainText("Vision Plus");
  await expect(row).toContainText("Historical piece count unknown; verify manually");
  await row.locator("summary").click();
  await expect(row).toContainText("VP-A");
  await expect(row).toContainText("VP-B");
  await row.locator("[data-recall-return]").click();
  await expect(page.locator(".merchant-recall-dialog")).toContainText("Historical piece count unknown; verify manually");
  await page.locator("[data-recall-location]").selectOption(locationId);
  await page.locator(`[data-recall-sku="${skuA}"]`).fill("9");
  await page.locator(".dialog-card button[type=submit]").click();
  await expect(page.locator("[data-recall-error]")).toContainText("up to the remaining pieces");
  expect(submitted).toHaveLength(0);
  await page.locator(`[data-recall-sku="${skuA}"]`).fill("3");
  await page.locator(".dialog-card button[type=submit]").click();
  await expect.poll(() => submitted.length).toBe(1);
  expect(submitted[0]).toMatchObject({ receivingLocationId: locationId, mode: "Return", lines: [{ skuId: skuA, quantity: 3 }] });

  await page.goto("/en/#/notifications", { waitUntil: "domcontentloaded" });
  await page.locator(`[data-merchant-recall-row="${recallId}"] [data-recall-return]`).click();
  await page.locator("[data-recall-location]").selectOption(locationId);
  await page.locator("[data-recall-mode]").selectOption("Change");
  await expect(page.locator("[data-recall-replacements]")).toBeVisible();
  await expect.poll(() => catalogPages.filter((pageNumber) => pageNumber === 2).length).toBeGreaterThan(0);
  await page.locator(`[data-recall-sku="${skuA}"]`).fill("2");
  await page.locator(`[data-replacement-sku="${skuB}"]`).fill("2");
  await page.locator(".dialog-card button[type=submit]").click();
  await expect.poll(() => submitted.length).toBe(2);
  expect(submitted[1]).toMatchObject({ receivingLocationId: locationId, mode: "Change", lines: [{ skuId: skuA, quantity: 2 }], replacementLines: [{ skuId: skuB, quantity: 2 }] });
});

test("Admin confirms a no-stock closure in Arabic before it reaches the API", async ({ page }) => {
  const recallId = "33333333-3333-3333-3333-333333333333";
  let noStockRequests = 0;
  await page.addInitScript(() => localStorage.setItem("lensee.language", "ar"));
  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "recall-ui-test", user: { userId: "11111111-1111-1111-1111-111111111111", username: "admin", fullName: "Admin", role: "Admin" } });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/merchant-expiry-recalls") return json([{ id: recallId, merchantName: "North Optics", productName: "Vision Plus", expiryDate: "2027-03-01", daysToExpiry: 90, status: "Active", soldPhysicalPieces: 4, returnedPhysicalPieces: 0, remainingPhysicalPieces: 4, skuBalances: [], noStockApproval: null }]);
    if (url.pathname === `/api/v1/merchant-expiry-recalls/${recallId}/no-stock`) { noStockRequests += 1; return json({ status: "Closed" }); }
    if (url.pathname.startsWith("/api/")) return json({ items: [], totalCount: 0 });
    return route.continue();
  });

  await page.goto("/ar/#/notifications", { waitUntil: "domcontentloaded" });
  await page.locator(`[data-merchant-recall-row="${recallId}"] [data-recall-no-stock]`).click();
  await page.locator(".dialog-input").fill("تم التحقق من الرفوف");
  await page.locator(".dialog-card button[type=submit]").click();
  await expect(page.getByRole("alertdialog")).toContainText("أكد عدم وجود قطع متبقية");
  await expect.poll(() => noStockRequests).toBe(0);
  await page.locator("[data-dialog-confirm]").click();
  await expect.poll(() => noStockRequests).toBe(1);
});

test("Warehouse clerk submits a noted no-stock request without closing the recall", async ({ page }) => {
  const recallId = "33333333-3333-3333-3333-333333333333";
  let noStockRequests = 0;
  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "recall-ui-test", user: { userId: "77777777-7777-7777-7777-777777777777", username: "warehouse", fullName: "Warehouse", role: "WarehouseClerk" } });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/merchant-expiry-recalls") return json([{ id: recallId, merchantName: "North Optics", productName: "Vision Plus", expiryDate: "2027-03-01", daysToExpiry: 90, status: "Active", soldPhysicalPieces: 4, returnedPhysicalPieces: 0, remainingPhysicalPieces: 4, skuBalances: [], noStockApproval: null }]);
    if (url.pathname === `/api/v1/merchant-expiry-recalls/${recallId}/no-stock`) { noStockRequests += 1; expect(route.request().postDataJSON()).toEqual({ note: "Checked merchant shelves" }); return json({ status: "Active", noStockApproval: { status: "Pending" } }); }
    if (url.pathname.startsWith("/api/")) return json({ items: [], totalCount: 0 });
    return route.continue();
  });

  await page.goto("/en/#/notifications", { waitUntil: "domcontentloaded" });
  await page.locator(`[data-merchant-recall-row="${recallId}"] [data-recall-no-stock]`).click();
  await page.locator(".dialog-input").fill("Checked merchant shelves");
  await page.locator(".dialog-card button[type=submit]").click();
  await expect.poll(() => noStockRequests).toBe(1);
  await expect(page.locator("[role=alertdialog]")).toHaveCount(0);
  await expect(page.locator("body")).toContainText("No-stock request submitted for Admin approval");
});
