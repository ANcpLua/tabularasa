-- Synthetic, idempotent test data only (zero real company or personal data).
INSERT INTO work_items (id, code, title, status, created_utc)
SELECT '00000000-0000-0000-0000-000000000001', 'US-001', 'Beispiel: Auftrag erfassen', 'Open', '2026-12-29T00:00:00Z'
WHERE NOT EXISTS (SELECT 1 FROM work_items WHERE code = 'US-001');

INSERT INTO work_items (id, code, title, status, created_utc)
SELECT '00000000-0000-0000-0000-000000000002', 'US-002', 'Beispiel: Freigabe pruefen', 'Done', '2026-12-29T00:05:00Z'
WHERE NOT EXISTS (SELECT 1 FROM work_items WHERE code = 'US-002');
