-- Disabled credential-free rows; rely on the migrated INTEGER strategy/revision defaults.
WITH RECURSIVE sequence(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM sequence WHERE n<40)
INSERT INTO providers
   (Id, Name, BaseUrl, ProtectedApiKey, Kind, Protocol,
    Enabled, TestConcurrency, TimeoutSeconds, SortOrder, CreatedAtUtc, UpdatedAtUtc)
SELECT printf('scrollbar-fixture-%02d',n), printf('Scrollbar fixture %02d',n), 'http://127.0.0.1:1/v1',
   '', 'OpenAiCompatibleApiKey', 'ChatCompletions', 0, 1, 5, n-100,
   datetime('now'), datetime('now') FROM sequence;
