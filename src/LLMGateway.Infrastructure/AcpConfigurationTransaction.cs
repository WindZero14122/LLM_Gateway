using LLMGateway.Core;

namespace LLMGateway.Infrastructure;

/// <summary>Coordinates SQLite persistence with the non-transactional local ACP files.</summary>
public static class AcpConfigurationTransaction
{
    public static async Task SaveAsync(
        AcpAgentConfigurationStore store,
        string providerId,
        AcpAgentOptions options,
        Func<Task> persistProvider)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(persistProvider);

        var staged = store.Stage(providerId, options);
        try
        {
            staged.Commit();
        }
        catch
        {
            staged.Discard();
            throw;
        }

        try
        {
            await persistProvider().ConfigureAwait(false);
        }
        catch (Exception persistException)
        {
            try
            {
                staged.Rollback();
            }
            catch (Exception rollbackException)
            {
                throw new AcpConfigurationTransactionException(
                    "供应商数据库未保存，且本机 ACP 配置回滚失败。请保留数据目录并手动检查配置。",
                    new AggregateException(persistException, rollbackException));
            }

            throw;
        }

        staged.Accept();
    }

    public static async Task DeleteAsync(
        AcpAgentConfigurationStore store,
        string providerId,
        Func<Task> deleteProvider)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(deleteProvider);

        var prepared = store.PrepareDelete(providerId);
        try
        {
            await deleteProvider().ConfigureAwait(false);
        }
        catch (Exception deleteException)
        {
            try
            {
                prepared.Restore();
            }
            catch (Exception restoreException)
            {
                throw new AcpConfigurationTransactionException(
                    "供应商数据库未删除，且本机 ACP 配置恢复失败。请保留数据目录并手动检查配置。",
                    new AggregateException(deleteException, restoreException));
            }

            throw;
        }

        prepared.DiscardQuarantine();
    }
}
