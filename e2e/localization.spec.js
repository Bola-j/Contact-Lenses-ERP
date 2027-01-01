const { test, expect } = require("@playwright/test");

async function mockAuthenticatedFrontend(page) {
  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const json = (body) => route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") {
      return json({
        accessToken: "localization-test-token",
        user: { userId: "11111111-1111-1111-1111-111111111111", username: "admin", fullName: "Primary Admin", role: "Admin" }
      });
    }
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/audit") {
      return json({
        items: [{
          id: "22222222-2222-2222-2222-222222222222",
          happenedAt: "2026-08-20T10:15:00Z",
          actorName: "Amina Hassan",
          actorType: "Admin",
          summary: "Created employee account Ahmed.",
          recordName: "Ahmed",
          entityType: "User",
          section: "admin"
        }],
        page: 1,
        pageSize: 50,
        totalCount: 1
      });
    }
    if (url.pathname === "/api/v1/integrations/shopify/status") return json({ isConfigured: true, isLegacyWebhookConfigured: false });
    if (url.pathname === "/api/v1/integrations/shopify/events") {
      return json({
        items: [{
          id: "33333333-3333-3333-3333-333333333333",
          status: "RequiresAttention",
          topic: "orders/create",
          receivedAt: "2026-08-20T10:30:00Z",
          detail: "Delivery accepted for processing.",
          verificationMode: "Hmac",
          shopifyOrderId: "1001",
          shopDomain: "example.myshopify.com",
          attemptCount: 1,
          payloadAvailable: true
        }],
        page: 1,
        pageSize: 25,
        totalCount: 1
      });
    }
    if (url.pathname === "/api/v1/integrations/shopify/sku-readiness/products") return json([]);
    if (url.pathname === "/api/v1/integrations/shopify/sku-readiness") return json({ items: [], page: 1, pageSize: 50, totalCount: 0 });
    if (url.pathname === "/api/v1/reports/catalog") return json([]);
    if (url.pathname.startsWith("/api/")) return json({});
    return route.continue();
  });
}

test("language switch keeps login content and document direction bilingual", async ({ page }) => {
  await page.goto("/ar/#/login", { waitUntil: "domcontentloaded" });

  await expect(page.locator("html")).toHaveAttribute("lang", "ar-EG");
  await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
  await expect(page.locator("#login-form")).toContainText("تسجيل الدخول");
  await expect(page.locator("#login-language-toggle")).toHaveText("English");

  await page.locator("#login-language-toggle").click();

  await expect(page.locator("html")).toHaveAttribute("lang", "en");
  await expect(page.locator("html")).toHaveAttribute("dir", "ltr");
  await expect(page.locator("#login-form")).toContainText("Sign in");
  await expect(page.locator("#login-language-toggle")).toHaveText("العربية");
});

test("login failures use Arabic and English semantic error messages", async ({ page }) => {
  await page.route("**/api/v1/auth/login", (route) => route.fulfill({ status: 401, body: "Unauthorized" }));
  await page.goto("/ar/#/login", { waitUntil: "domcontentloaded" });
  await page.locator("#username").fill("wrong");
  await page.locator("#password").fill("wrong-password");
  await page.locator("#login-submit").click();
  await expect(page.locator("#login-error")).toHaveText("اسم المستخدم أو كلمة المرور غير صحيحة.");

  await page.locator("#login-language-toggle").click();
  await page.locator("#username").fill("wrong");
  await page.locator("#password").fill("wrong-password");
  await page.locator("#login-submit").click();
  await expect(page.locator("#login-error")).toHaveText("Username or password is incorrect.");
});

test("Arabic dashboard renders command and workspace copy from semantic keys", async ({ page }) => {
  await mockAuthenticatedFrontend(page);
  await page.goto("/ar/#/dashboard", { waitUntil: "domcontentloaded" });
  await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
  await expect(page.locator(".command-grid")).toContainText("قائمة العمليات");
  await expect(page.locator(".command-grid")).toContainText("متابعة المخزون");
  await expect(page.locator(".workspace-card-grid")).toContainText("النقد والبنوك والمحافظ");
});

test("Arabic Supply form renders semantic labels and language navigation changes direction", async ({ page }) => {
  await mockAuthenticatedFrontend(page);
  await page.route("**/api/v1/inventory/locations", (route) => route.fulfill({ status: 200, contentType: "application/json", body: "[]" }));
  await page.goto("/ar/#/supply", { waitUntil: "domcontentloaded" });
  await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
  await expect(page.locator("#supply-detail h2")).toHaveText("تفاصيل الشحنة");
  await expect(page.locator("#supply-search")).toHaveAttribute("placeholder", "بحث في الشحنات");
  const notes = page.locator("#supply-notes");
  await notes.fill("Supplier agreed to deliver on Friday");
  await page.locator("#supply-add-line").click();
  await page.locator(".supply-line-notes").nth(1).fill("Second carton note");
  await page.locator("#language-toggle").click();
  await expect(page.locator("html")).toHaveAttribute("dir", "ltr");
  await expect(page).toHaveURL(/\/en\/#\/supply$/);
});

test("Reports retain their route when the presentation language changes", async ({ page }) => {
  await mockAuthenticatedFrontend(page);
  await page.goto("/en/#/reports", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#report-filter-from")).toBeVisible();
  await expect(page.locator("#report-filter-from")).toHaveAttribute("type", "text");
  await expect(page.locator("#report-filter-from")).toHaveAttribute("placeholder", "dd/mm/yyyy");
  await page.locator("#report-filter-from").fill("01/09/2026");
  await page.locator("#report-filter-supply-status").selectOption("Draft");
  await page.locator("#language-toggle").click();
  await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
  await expect(page).toHaveURL(/\/ar\/#\/reports$/);
});

test("Arabic covers audit and Shopify workspaces and restores their English copy", async ({ page }) => {
  await mockAuthenticatedFrontend(page);
  await page.goto("/ar/#/audit", { waitUntil: "domcontentloaded" });

  await expect(page.locator("#page-title")).toHaveText("سجل التدقيق");
  await expect(page.locator("#audit-count")).toHaveText("1 حدث");
  await expect(page.locator("#audit-rows")).toContainText("تم إنشاء حساب الموظف Ahmed.");
  await expect(page.locator("#audit-search")).toHaveAttribute("placeholder", "شخص أو اسم سجل أو إجراء أو قيمة محفوظة");

  await page.evaluate(() => { location.hash = "/integrations"; });
  await expect(page.locator("#page-title")).toHaveText("استلام الطلبات الإلكترونية");
  await expect(page.locator("#shopify-queue-count")).toHaveText("1 حدث");
  await expect(page.locator("#shopify-event-list")).toContainText("يحتاج مراجعة");
  await expect(page.locator("#shopify-event-list")).toContainText("تم قبول الطلب للمعالجة.");
  await expect(page.locator("#shopify-sku-readiness")).toContainText("لا توجد رموز أصناف ERP نشطة تطابق هذا العرض.");

  await page.locator("#language-toggle").click();
  await expect(page.locator("html")).toHaveAttribute("dir", "ltr");
  await expect(page.locator("#page-title")).toHaveText("Online intake");
  await expect(page.locator("#shopify-event-list")).toContainText("Needs review");
  await expect(page.locator("#shopify-event-list")).toContainText("Delivery accepted for processing.");
});

test("Arabic forms submit canonical English system values", async ({ page }) => {
  const currentUserId = "11111111-1111-1111-1111-111111111111";
  const locationId = "44444444-4444-4444-4444-444444444444";
  let submittedUser = null;

  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const method = route.request().method();
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") {
      return json({ accessToken: "canonical-test-token", user: { userId: currentUserId, username: "admin", fullName: "Primary Admin", role: "Admin" } });
    }
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/users" && method === "GET") {
      return json([{ id: currentUserId, username: "admin", fullName: "Primary Admin", role: "Admin", locationId: null, isActive: true, isPrimaryAdmin: true, canDelete: false }]);
    }
    if (url.pathname === "/api/v1/inventory/locations" && method === "GET") {
      return json([{ id: locationId, name: "مخزن روكسي", locationType: "Retail", isActive: true }]);
    }
    if (url.pathname === "/api/v1/users" && method === "POST") {
      submittedUser = route.request().postDataJSON();
      return json({ id: "55555555-5555-5555-5555-555555555555", ...submittedUser }, 201);
    }
    if (url.pathname.startsWith("/api/")) return json({});
    return route.continue();
  });

  await page.goto("/ar/#/admin", { waitUntil: "domcontentloaded" });
  await page.locator("#admin-user-full-name").fill("أحمد حسن");
  await page.locator("#admin-user-username").fill("ahmed.hassan");
  await page.locator("#admin-user-role").selectOption("WarehouseClerk");
  await page.locator("#admin-user-location").selectOption(locationId);
  await page.locator("#admin-user-password").fill("Temporary123!");
  await page.locator("#admin-user-confirm-password").fill("Temporary123!");

  await expect(page.locator("#admin-user-role")).toHaveValue("WarehouseClerk");

  await page.locator("#admin-create-user-form button[type='submit']").click();
  await expect.poll(() => submittedUser).not.toBeNull();
  expect(submittedUser).toMatchObject({
    fullName: "أحمد حسن",
    username: "ahmed.hassan",
    role: "WarehouseClerk",
    locationId
  });
});


test("Arabic routes localize location types, catalog brand chips, and reports aria-labels", async ({ page }) => {
  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const method = route.request().method();
    const json = (body, status = 200) => route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") {
      return json({ accessToken: "ar-audit-token", user: { userId: "11111111-1111-1111-1111-111111111111", username: "admin", fullName: "Primary Admin", role: "Admin" } });
    }
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/finance/daily-metrics") {
      return json({
        areas: [{ id: "loc-1", name: "roxy", locationType: "MainWarehouse" }, { id: "loc-2", name: "Mohamed Naguib", locationType: "SubWarehouse" }],
        items: [{ locationId: "loc-1", locationName: "roxy", locationType: "MainWarehouse", netSales: 100, financeInflow: 100, financeOutflow: 0, netFinance: 100 }],
        sales: { grossSales: 100, returns: 0, netSales: 100 },
        finance: { inflow: 100, outflow: 0, net: 100 },
        totalCount: 1,
        pageSize: 8,
        totalPages: 1
      });
    }
    if (url.pathname === "/api/v1/catalog/brands" && method === "GET") {
      return json([{ id: "brand-1", name: "Orion" }]);
    }
    if (url.pathname === "/api/v1/catalog/brands" && method === "POST") {
      return json({
        errors: {
          OperationLines: ["Exchange returned and replacement quantities must match per product in physical pieces: Clear Vision Colored Lenses BOX2 9 months (monthly) (returned 2, replaced 1)."]
        }
      }, 400);
    }
    if (url.pathname === "/api/v1/catalog/categories" && method === "GET") {
      return json([]);
    }
    if (url.pathname === "/api/v1/catalog/categories/tree" && method === "GET") {
      return json([]);
    }
    if (url.pathname === "/api/v1/reports/catalog") {
      return json([{ key: "merchant-expiry-recalls", formats: ["csv", "pdf"], groupingLevels: [] }]);
    }
    if (url.pathname === "/api/v1/reports/merchant-expiry-recalls") {
      return json({
        items: [{ merchantName: "Al Noor", productName: "Orion Lens", expiryDate: "2026-12-31", soldPhysicalPieces: 10, returnedPhysicalPieces: 10, remainingPhysicalPieces: 0, resolutionNote: "All recorded sales are accounted for by confirmed returns.", skus: [] }],
        totalCount: 1, page: 1, pageSize: 50
      });
    }
    if (url.pathname === "/api/v1/audit") {
      return json({
        items: [{ id: "aud-1", happenedAt: "2026-12-30T10:00:00Z", actorName: "Primary Admin", actorType: "Admin", action: "TransferPrimaryAdmin", entityType: "System", section: "admin", recordName: "system REF-HKMV-NYH2-XJE5-6DPX", summary: "Transferred primary Administrator authority to Ahmed." }],
        totalCount: 1, page: 1, pageSize: 50
      });
    }
    if (url.pathname === "/api/v1/notifications") {
      return json({
        items: [
          { id: "ntf-0", alertType: "MerchantExpiryRecall", referenceType: "MerchantExpiryRecall", referenceId: "8af1ea1a-3ede-4694-b76e-27e43efc43d5", referenceCode: "MRC-8AF1EA1A3EDE4694B76E27E43EFC43D5", actionLabel: "Open merchant recalls", message: "Merchant expiry recall: QA Vision Care Pharmacy has Clear Vision Colored Lenses BOX2 9 months (monthly) (CV-BHAZEL-(-10.00)-PACK2, CV-BHAZEL-(-9.00)-PACK2), expiring 12/09/2027. The product is approaching expiry. Confirm physical quantities by SKU before starting a return or change.", referenceTitle: "QA Vision Care Pharmacy / Clear Vision Colored Lenses BOX2 9 months (monthly) / 12/09/2027", isRead: true, createdAt: "2026-12-27T04:49:48Z" },
          { id: "ntf-1", alertType: "OpenPaymentWeeklySummary", referenceType: "PaymentLog", message: "Open-payment weekly summary: 2 log(s), 1 merchant(s), total 8800, paid 0, remaining 8800, refund due 0. Statuses: PendingAccountant: 2.", referenceTitle: "Open-payment weekly summary", isRead: false, createdAt: "2026-12-30T10:00:00Z" },
          { id: "ntf-2", alertType: "ReturnApproval", referenceType: "Operation", message: "Return OP-20261222092009-214 was physically confirmed. Finance may review its held entitlement.", referenceTitle: "OP-20261222092009-214", isRead: false, createdAt: "2026-12-30T10:01:00Z" },
          { id: "ntf-3", alertType: "Expiry", referenceType: "InventoryBatch", message: "Expiry alert at roxy: ORI-SOL-300ML - Orion Solution lot No lot has 10 pack(s) and is near expiry on 30/12/2026. Review the batch before selling or transferring.", referenceTitle: "ORI-SOL-300ML - Orion Solution / No lot", isRead: false, createdAt: "2026-12-30T10:02:00Z" }
        ],
        totalCount: 4, page: 1, pageSize: 50
      });
    }
    if (url.pathname === "/api/v1/integrations/shopify/sku-readiness") {
      return json({
        items: [{ skuCode: "ORION-01", productName: "Orion Lens", wearCycle: "Monthly", wearDuration: "9 months", piecesPerPack: 2, sellMode: "SealedPackOnly", status: "Ready" }],
        totalCount: 1, page: 1, pageSize: 20
      });
    }
    if (url.pathname.startsWith("/api/")) return json({ items: [], totalCount: 0, page: 1, pageSize: 50 });
    return route.continue();
  });

  await page.goto("/ar/#/dashboard", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#daily-finance-dashboard-area")).toContainText("المخزن الرئيسي");
  await expect(page.locator("#daily-finance-dashboard-area")).toContainText("مخزن فرعي");
  await expect(page.locator("#daily-finance-dashboard-area")).not.toContainText("MainWarehouse");
  await expect(page.locator("#daily-finance-dashboard-area")).not.toContainText("SubWarehouse");
  await expect(page.locator("#daily-finance-dashboard-content")).toContainText("المخزن الرئيسي");

  await page.goto("/ar/#/catalog", { waitUntil: "domcontentloaded" });
  await expect(page.locator("[data-brand-id='brand-1']")).toHaveText("تعديل Orion");
  await page.locator("#brand-name").fill("New Brand");
  await page.locator("#brand-submit").click();
  await expect(page.locator("#brand-error")).toContainText("يجب أن تتطابق كميات المرتجع والبديل في الاستبدال لكل منتج بالقطع الفعلية:");
  await expect(page.locator("#brand-error")).toContainText("Clear Vision Colored Lenses BOX2 9 months (monthly)");
  await expect(page.locator("#brand-error")).toContainText("المرتجع");
  await expect(page.locator("#brand-error")).toContainText("البديل");
  await expect(page.locator("#brand-error")).not.toContainText("تعذر إتمام الطلب بسبب قاعدة تحقق في النظام");
  await expect(page.locator("#brand-error")).not.toContainText("Exchange returned");
  const errorStyle = await page.locator("#brand-error").evaluate((el) => {
    const s = getComputedStyle(el);
    return { direction: s.direction, textAlign: s.textAlign };
  });
  expect(errorStyle).toEqual({ direction: "rtl", textAlign: "right" });

  await page.goto("/ar/#/reports", { waitUntil: "domcontentloaded" });
  const firstExportGroup = page.locator(".report-format-actions").first();
  await expect(firstExportGroup).toHaveAttribute("aria-label", /^صيغ تصدير /);
  await expect(page.locator("#report-merchant-expiry-recalls")).toContainText("جميع المبيعات المسجلة تمت تسويتها بمرتجعات مؤكدة.");

  await page.goto("/ar/#/audit", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#audit-rows")).toContainText("النظام");
  await expect(page.locator("#audit-rows")).toContainText("تم نقل صلاحية المدير الأساسي إلى");
  await expect(page.locator("#audit-rows")).not.toContainText("system REF-");

  await page.goto("/ar/#/notifications", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#notification-list")).toContainText("استدعاء صلاحية لدى التاجر:");
  await expect(page.locator("#notification-list")).toContainText("CV-BHAZEL-(-10.00)-PACK2");
  await expect(page.locator("#notification-list")).not.toContainText("افتح السجل المرتبط لمراجعة هذا التحديث.");
  await expect(page.locator("[data-resolve-notification='ntf-0']")).not.toHaveText("فتح السجل المرتبط");
  await expect(page.locator("#notification-list")).toContainText("الملخص الأسبوعي للمدفوعات المفتوحة:");
  await expect(page.locator("#notification-list")).toContainText("الحالات:");
  await expect(page.locator("#notification-list")).toContainText("تم التأكيد الفعلي للمرتجع");
  await expect(page.locator("#notification-list")).toContainText("بدون رقم تشغيلة");
  await expect(page.locator("#notification-list")).not.toContainText("No lot");
  await expect(page.locator("#notification-list")).not.toContainText("Open-payment weekly summary");

  await page.goto("/ar/#/integrations", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#shopify-sku-readiness")).toContainText("9 أشهر");
  await expect(page.locator("#shopify-sku-readiness")).not.toContainText("9 months");
});
