const { test, expect } = require("@playwright/test");

test("Audit history labels sign-in and sign-out and resolves user UUIDs", async ({ page }) => {
  const userId = "11111111-1111-1111-1111-111111111111";
  const loginId = "22222222-2222-2222-2222-222222222222";
  const logoutId = "33333333-3333-3333-3333-333333333333";
  const user = { id: userId, username: "amina", fullName: "Amina Saleh", role: "Admin", isActive: true };
  const events = [
    { id: loginId, entityType: "User", entityId: userId, action: "Login", actorName: userId, actorType: "Admin", actorId: userId, happenedAt: "2026-12-08T08:00:00Z", section: "admin", summary: "Changed user account.", recordName: userId, changes: [{ field: "userId", before: null, after: userId }] },
    { id: logoutId, entityType: "User", entityId: userId, action: "Logout", actorName: userId, actorType: "Admin", actorId: userId, happenedAt: "2026-12-08T08:30:00Z", section: "admin", summary: "Changed user account.", recordName: userId, changes: [] }
  ];

  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const json = (body) => route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "audit-label-test", user: { userId, username: "amina", fullName: "Amina Saleh", role: "Admin" } });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/users") return json([user]);
    if (url.pathname === "/api/v1/audit") return json({ items: events, page: 1, pageSize: 50, totalCount: events.length });
    if (url.pathname === `/api/v1/audit/${loginId}`) return json(events[0]);
    if (url.pathname.startsWith("/api/")) return json({ items: [], totalCount: 0 });
    return route.continue();
  });

  await page.goto("/en/#/audit", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#audit-rows")).toContainText("Signed in: Amina Saleh");
  await expect(page.locator("#audit-rows")).toContainText("Signed out: Amina Saleh");
  await expect(page.locator("#audit-rows")).not.toContainText(userId);
  await page.locator(`[data-audit-detail="${loginId}"]`).click();
  await expect(page.locator("#audit-detail")).toContainText("Signed in: Amina Saleh");
  await expect(page.locator("#audit-detail")).not.toContainText(userId);

  await page.goto("/ar/#/audit", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#audit-rows")).toContainText("تم تسجيل الدخول: Amina Saleh");
  await expect(page.locator("#audit-rows")).toContainText("تم تسجيل الخروج: Amina Saleh");
  await expect(page.locator("#audit-rows")).not.toContainText(userId);
  await page.locator(`[data-audit-detail="${loginId}"]`).click();
  await expect(page.locator("#audit-detail")).toContainText("تم تسجيل الدخول: Amina Saleh");
  await expect(page.locator("#audit-detail")).not.toContainText(userId);
});

test("Audit history localizes settings and hides unresolved source navigation", async ({ page }) => {
  const userId = "11111111-1111-1111-1111-111111111111";
  const eventId = "44444444-4444-4444-4444-444444444444";
  const legacyEventId = "55555555-5555-5555-5555-555555555555";
  const event = {
    id: eventId,
    entityType: "SystemSetting",
    entityId: "00000000-0000-0000-0000-000000000000",
    action: "Updated",
    actorName: "Amina Saleh",
    actorType: "Admin",
    actorId: userId,
    happenedAt: "2027-01-01T20:21:11Z",
    section: "inventory",
    summary: "Disabled automatic replenishment schedule.",
    recordName: "Automatic replenishment schedule",
    canOpenRecord: false,
    changes: [{ field: "Enabled", before: "True", after: "False" }]
  };
  const legacyEvent = { ...event, id: legacyEventId, changes: [{ field: "Enabled", after: "False" }] };

  await page.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    const json = (body) => route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
    if (url.pathname === "/health") return json({ status: "Healthy" });
    if (url.pathname === "/api/v1/auth/refresh") return json({ accessToken: "audit-settings-test", user: { userId, username: "amina", fullName: "Amina Saleh", role: "Admin" } });
    if (url.pathname === "/api/v1/notifications/unread-count") return json({ count: 0 });
    if (url.pathname === "/api/v1/users") return json([{ id: userId, username: "amina", fullName: "Amina Saleh", role: "Admin", isActive: true }]);
    if (url.pathname === "/api/v1/audit") return json({ items: [event, legacyEvent], page: 1, pageSize: 50, totalCount: 2 });
    if (url.pathname === `/api/v1/audit/${eventId}`) return json(event);
    if (url.pathname === `/api/v1/audit/${legacyEventId}`) return json(legacyEvent);
    if (url.pathname.startsWith("/api/")) return json({ items: [], totalCount: 0 });
    return route.continue();
  });

  await page.goto("/en/#/audit", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#audit-rows")).toContainText("Disabled automatic replenishment schedule.");
  await expect(page.locator("#audit-rows [data-audit-source]")).toHaveCount(0);
  await page.locator(`[data-audit-detail="${eventId}"]`).click();
  await expect(page.locator("#audit-detail")).toContainText("Enabled");
  await expect(page.locator("#audit-detail")).toContainText("Disabled");
  await expect(page.locator("#audit-open-detail-source")).toHaveCount(0);

  await page.goto("/ar/#/audit", { waitUntil: "domcontentloaded" });
  await expect(page.locator("#audit-rows")).toContainText("تم إيقاف جدولة التزويد التلقائي.");
  await expect(page.locator("#audit-rows")).toContainText("جدولة التزويد التلقائي");
  await expect(page.locator("#audit-rows [data-audit-source]")).toHaveCount(0);
  await page.locator(`[data-audit-detail="${eventId}"]`).click();
  await expect(page.locator("#audit-detail")).toContainText("التفعيل");
  await expect(page.locator("#audit-detail")).toContainText("كان: مفعّل");
  await expect(page.locator("#audit-detail")).toContainText("أصبح: معطّل");
  await expect(page.locator("#audit-detail")).not.toContainText("False");
  await expect(page.locator("#audit-detail")).not.toContainText("True");
  await expect(page.locator("#audit-detail")).not.toContainText("OP-E59X-WCMM-5LHS-8XBR");
  await expect(page.locator("#audit-open-detail-source")).toHaveCount(0);
  await page.locator(`[data-audit-detail="${legacyEventId}"]`).click();
  await expect(page.locator("#audit-detail")).toContainText("المحفوظ: معطّل");
});
