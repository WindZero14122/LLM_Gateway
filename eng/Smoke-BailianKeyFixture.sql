-- Only seeded into Smoke-PublishedApp's unique isolated database.
BEGIN IMMEDIATE;
INSERT INTO providers
    (Id, Name, BaseUrl, ProtectedApiKey, Kind, Protocol, Enabled, TestConcurrency, TimeoutSeconds, SortOrder,
     PrimaryCredentialId, CredentialStrategy, CredentialRevision, CreatedAtUtc, UpdatedAtUtc)
VALUES ('b75-ui-provider', 'Bailian UI fixture provider', 'http://127.0.0.1:1/v1', '__FIXTURE_ENVELOPE__',
        'OpenAiCompatibleApiKey', 'ChatCompletions', 1, 1, 5, -100, 'b75-ui-credential', 0, 0, datetime('now'), datetime('now'));
INSERT INTO provider_credentials
    (Id, ProviderId, Alias, ProtectedApiKey, BaseUrlBinding, ProtocolBinding, Enabled, SortOrder)
VALUES ('b75-ui-credential', 'b75-ui-provider', 'Synthetic', '__FIXTURE_ENVELOPE__',
        'http://127.0.0.1:1/v1', 'ChatCompletions', 1, 0);
INSERT INTO provider_models
    (Id, ProviderId, UpstreamModelId, DisplayName, CapabilitiesJson, ModelTypesJson, PrimaryModelType,
     UseFastMode, Enabled, SortOrder, CreatedAtUtc, UpdatedAtUtc)
VALUES ('b75-ui-model', 'b75-ui-provider', 'b75-upstream-vector', 'Bailian UI fixture model', '{}', '["Embedding"]',
        'Embedding', 0, 1, 0, datetime('now'), datetime('now'));
INSERT INTO exposed_models
    (Id, PublicModelId, DisplayName, Kind, DirectProviderModelId, Enabled, SortOrder, CreatedAtUtc, UpdatedAtUtc)
VALUES ('b75-ui-exposure', 'b75-public-vector', 'Bailian UI fixture exposure', 'Direct', 'b75-ui-model',
        1, 0, datetime('now'), datetime('now'));
INSERT INTO local_api_keys (Id, Name, KeyHash, Enabled, CreatedAtUtc)
VALUES ('b75-ui-key', 'Bailian UI fixture key', '__FIXTURE_HASH__', 1, datetime('now'));
COMMIT;
