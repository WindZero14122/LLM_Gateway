using System.Collections.ObjectModel;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

public sealed class RacePoolCard : System.ComponentModel.INotifyPropertyChanged
{
    private StoredExposedModel _exposed;
    private StoredRacePool _pool;
    private readonly StoredGatewaySnapshot _snapshot;
    private bool _unknownCapabilities;
    private bool _internalReuse;

    public RacePoolCard(StoredExposedModel exposed, StoredRacePool pool, StoredGatewaySnapshot snapshot)
    {
        _exposed = exposed;
        _pool = pool;
        _snapshot = snapshot;
        _unknownCapabilities = pool.AllowUnknownCapabilities;
        _internalReuse = pool.EnableInternalReuse;
        RebuildMembers(snapshot);
    }

    public StoredExposedModel Source => _exposed;
    public StoredRacePool Pool => _pool;
    public string PublicModelId => _exposed.PublicModelId;
    public bool IsEnabled => _exposed.Enabled;
    public bool UnknownCapabilities => _unknownCapabilities;
    public bool InternalReuse => _internalReuse;
    public ObservableCollection<RaceMemberCard> CompetitionMembers { get; } = new();
    public ObservableCollection<RaceMemberCard> FallbackMembers { get; } = new();
    public string StateText => _exposed.Enabled ? "已启用" : "已停用";

    public Microsoft.UI.Xaml.Media.Brush CardBackground => _exposed.Enabled
        ? (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["CardBackgroundFillColorDefaultBrush"]
        : new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 92, 26, 26));

    public void ApplyEnabled(bool enabled)
    {
        _exposed = _exposed with { Enabled = enabled };
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsEnabled)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(StateText)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CardBackground)));
    }

    public void ApplyPool(StoredRacePool pool)
    {
        _pool = pool;
        _unknownCapabilities = pool.AllowUnknownCapabilities;
        _internalReuse = pool.EnableInternalReuse;
        SyncMembers(CompetitionMembers, pool.Members.Where(m => m.Stage == RaceMemberStage.Competition).OrderBy(m => m.Priority));
        SyncMembers(FallbackMembers, pool.Members.Where(m => m.Stage == RaceMemberStage.Fallback).OrderBy(m => m.Priority));

        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Pool)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(UnknownCapabilities)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(InternalReuse)));
    }

    private void SyncMembers(ObservableCollection<RaceMemberCard> collection, IEnumerable<StoredRacePoolMember> updatedMembers)
    {
        var targetList = updatedMembers.Select(static m => m with { IsEnabled = true }).ToList();
        var existingById = collection.ToDictionary(card => card.Source.Id, StringComparer.OrdinalIgnoreCase);

        // Rebuild the visual order after a confirmed save. Reusing cards keeps
        // detail text stable, while Remove/Insert avoids ListView Moves during
        // container recycling that produced blank rows and stranded heights.
        while (collection.Count > 0)
            collection.RemoveAt(collection.Count - 1);

        foreach (var target in targetList)
        {
            if (existingById.TryGetValue(target.Id, out var existingCard))
                existingCard.UpdateSource(target);
            else
                existingById[target.Id] = new RaceMemberCard(this, target, _snapshot);
            collection.Add(existingById[target.Id]);
        }
    }

    public void UpdateSortOrder(int sortOrder)
    {
        if (_exposed.SortOrder == sortOrder)
        {
            return;
        }

        _exposed = _exposed with { SortOrder = sortOrder };
    }

    private void RebuildMembers(StoredGatewaySnapshot snapshot)
    {
        _pool = _pool with { Members = _pool.Members.Select(static member => member with { IsEnabled = true }).ToArray() };
        foreach (var member in _pool.Members.OrderBy(static item => item.Stage).ThenBy(static item => item.Priority))
        {
            var entry = new RaceMemberCard(this, member, snapshot);
            (member.Stage == RaceMemberStage.Fallback ? FallbackMembers : CompetitionMembers).Add(entry);
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}
public sealed class RaceMemberCard
{
    private StoredRacePoolMember _source;

    public RaceMemberCard(RacePoolCard poolCard, StoredRacePoolMember source, StoredGatewaySnapshot? snapshot = null)
    {
        PoolCard = poolCard;
        _source = source;
        if (snapshot is null)
        {
            Label = source.ProviderModelId;
            Detail = source.ProviderModelId;
            IsAvailable = true;
            return;
        }

        var model = snapshot.ProviderModels.FirstOrDefault(item => string.Equals(item.Id, source.ProviderModelId, StringComparison.OrdinalIgnoreCase));
        var provider = model is null ? null : snapshot.Providers.FirstOrDefault(item => string.Equals(item.Id, model.ProviderId, StringComparison.OrdinalIgnoreCase));
        IsAvailable = model is { Enabled: true } && provider is { Enabled: true };
        Label = model is null ? "已删除模型" : provider is null ? model.DisplayName : provider.Name + "/" + model.DisplayName;
        Detail = model is null
            ? source.ProviderModelId
            : model.UpstreamModelId + (IsAvailable ? string.Empty : " · 模型不可用");
    }

    public RacePoolCard PoolCard { get; }
    public StoredRacePoolMember Source => _source;
    public string Label { get; }
    public string Detail { get; }
    public bool IsAvailable { get; }

    public void UpdateSource(StoredRacePoolMember source)
    {
        _source = source;
    }
}
