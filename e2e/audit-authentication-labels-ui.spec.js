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
