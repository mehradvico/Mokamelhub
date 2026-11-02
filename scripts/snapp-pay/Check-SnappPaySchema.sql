-- Read-only checks. Run against the shop database or a separate restored copy.
-- Do not return customer data, payment tokens, or merchant credentials.
SET NOCOUNT ON;

SELECT DB_NAME() AS DatabaseName;

IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NOT NULL
    EXEC(N'SELECT MigrationId FROM dbo.__EFMigrationsHistory
           WHERE MigrationId = ''20260722192417_AddSnappPayAndRemoveWallet'';');
ELSE
    SELECT 'Migration history table is missing' AS CheckResult;

SELECT expected.ColumnName,
       CASE WHEN actual.column_id IS NULL THEN 'MISSING' ELSE 'PRESENT' END AS CheckResult,
       TYPE_NAME(actual.user_type_id) AS ActualType,
       actual.max_length AS ActualMaxLengthBytes,
       actual.is_nullable AS IsNullable
FROM (VALUES
    (N'GatewayStatus'), (N'GatewayAmountRial'), (N'GatewayCanceledAt'),
    (N'GatewayLastError'), (N'GatewaySettledAt'), (N'GatewayTransactionId'),
    (N'GatewayUpdatedAt'), (N'GatewayVerifiedAt')
) expected(ColumnName)
LEFT JOIN sys.columns actual
    ON actual.object_id = OBJECT_ID(N'dbo.Payments')
   AND actual.name = expected.ColumnName;

SELECT i.name, i.is_unique, i.is_disabled, i.filter_definition,
       c.name AS ColumnName, ic.key_ordinal
FROM sys.indexes i
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE i.object_id = OBJECT_ID(N'dbo.Payments')
  AND i.name = N'IX_Payments_GatewayTransactionId';

IF OBJECT_ID(N'dbo.Banks', N'U') IS NOT NULL
    EXEC(N'SELECT Id, Label, Active FROM dbo.Banks
           WHERE Id = 5 OR Label = ''snapppay'';');

IF OBJECT_ID(N'dbo.Merchants', N'U') IS NOT NULL
    EXEC(N'SELECT Id, BankId, Active FROM dbo.Merchants WHERE BankId = 5;');

-- The existing migration also removes wallet data. Inspect before applying it.
SELECT CASE WHEN OBJECT_ID(N'dbo.Wallets', N'U') IS NULL THEN 0 ELSE 1 END AS WalletTableExists,
       CASE WHEN COL_LENGTH(N'dbo.ProductOrders', N'WalletPrice') IS NULL THEN 0 ELSE 1 END AS WalletPriceColumnExists;
