-- Fresh, isolated V2 training stack only. One persistent QA identity per role
-- used by the master plan. The setup script replaces the password placeholder
-- from process memory; no plaintext password is written to this file.

insert into identity.users (
  id, username, password_hash, full_name, role, location_id, is_active, is_primary_admin
)
values
  ('bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbb1', 'e2e_admin', '<hash:ENV:LENSEE_E2E_PASSWORD>', 'V2 Tutorial Admin', 'Admin', null, true, true),
  ('bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbb4', 'e2e_erp_admin', '<hash:ENV:LENSEE_E2E_PASSWORD>', 'V2 Tutorial ERP Admin', 'ERPAdmin', null, true, false),
  ('bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbb3', 'e2e_accountant', '<hash:ENV:LENSEE_E2E_PASSWORD>', 'V2 Tutorial Accountant', 'Accountant', null, true, false)
on conflict (id) do nothing;
