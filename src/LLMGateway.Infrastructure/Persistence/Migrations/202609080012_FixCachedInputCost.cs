using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LLMGateway.Infrastructure.Persistence.Migrations;

/// <summary>
/// 修复历史计费：OpenAI 风格 InputTokens/prompt_tokens 包含缓存读写子集，
/// 输入价格只能应用于扣除缓存读写后的非缓存输入。该迁移按账本快照重算已有费用。
/// </summary>
[DbContext(typeof(GatewayDbContext))]
[Migration("202609080012_FixCachedInputCost")]
public partial class FixCachedInputCost : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE upstream_attempts
            SET
                CalculatedCost = CASE
                    WHEN (InputTokens IS NOT NULL AND InputPricePerMillionTokens IS NOT NULL)
                      OR (CachedReadTokens IS NOT NULL AND CachedReadPricePerMillionTokens IS NOT NULL)
                      OR (CacheWriteTokens IS NOT NULL AND CacheWritePricePerMillionTokens IS NOT NULL)
                      OR (OutputTokens IS NOT NULL AND OutputPricePerMillionTokens IS NOT NULL)
                    THEN ROUND((
                        CASE
                            WHEN InputTokens IS NOT NULL AND InputPricePerMillionTokens IS NOT NULL
                            THEN MAX(InputTokens - COALESCE(CachedReadTokens, 0) - COALESCE(CacheWriteTokens, 0), 0) * InputPricePerMillionTokens
                            ELSE 0
                        END
                        + CASE
                            WHEN CachedReadTokens IS NOT NULL AND CachedReadPricePerMillionTokens IS NOT NULL
                            THEN CachedReadTokens * CachedReadPricePerMillionTokens
                            ELSE 0
                          END
                        + CASE
                            WHEN CacheWriteTokens IS NOT NULL AND CacheWritePricePerMillionTokens IS NOT NULL
                            THEN CacheWriteTokens * CacheWritePricePerMillionTokens
                            ELSE 0
                          END
                        + CASE
                            WHEN OutputTokens IS NOT NULL AND OutputPricePerMillionTokens IS NOT NULL
                            THEN OutputTokens * OutputPricePerMillionTokens
                            ELSE 0
                          END
                    ) / 1000000.0, 6)
                    ELSE NULL
                END,
                CostSource = CASE
                    WHEN (InputTokens IS NOT NULL AND InputPricePerMillionTokens IS NOT NULL)
                      OR (CachedReadTokens IS NOT NULL AND CachedReadPricePerMillionTokens IS NOT NULL)
                      OR (CacheWriteTokens IS NOT NULL AND CacheWritePricePerMillionTokens IS NOT NULL)
                      OR (OutputTokens IS NOT NULL AND OutputPricePerMillionTokens IS NOT NULL)
                    THEN 'configured'
                    ELSE NULL
                END;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // 旧的高估值无法安全恢复；Token 与价格快照仍保留，必要时可由人工工具重新计算。
    }
}
