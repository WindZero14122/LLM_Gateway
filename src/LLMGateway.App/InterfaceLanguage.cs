using System.ComponentModel;

namespace LLMGateway.App;

internal sealed record InterfaceLanguage(string Id, string Name, InterfaceText Text)
{
    internal const string SettingKey = "Ui.Language";

    internal static readonly InterfaceLanguage Chinese = new("zh-CN", "简体中文", new());
    internal static readonly InterfaceLanguage Classical = new("classical-chinese", "文言文", Chinese.Text with
    {
        Home = "首卷", Routes = "择模", Connections = "通联", Providers = "供商", Projects = "诸项", Skills = "诸技",
        Search = "搜寻", Keys = "密钥", Usage = "计录", Settings = "设定", About = "本器志",
        Appearance = "仪容", Window = "窗与启", MemorySync = "记与同", Sidebar = "侧栏", Diagnostics = "察故",
        Language = "界面用语", SettingsCategories = "设定诸类", ModelPicker = "择模型",
        LastDay = "近一日", RecentRequests = "近来之请", NoRequests = "近来无请", RequestLog = "阅请录",
        Up = "移上", Down = "移下"
    });
    internal static readonly InterfaceLanguage Dragon = new("gpt-defensive-dragon", "GPT正宗防御性龙语", Chinese.Text with
    {
        Home = "首页（仅概览）", Routes = "路由（非直连）", Connections = "连接（非连通）",
        Providers = "供应商（来源）", Projects = "项目（按范围）", Skills = "技能（非执行）",
        Search = "搜索（仅检索）", Keys = "Key（非授权）", Usage = "统计（按记录）",
        Settings = "设置（分范围）", About = "关于（仅供参考）",
        Appearance = "外观（仅界面）", Window = "窗口与启动", MemorySync = "记忆与同步",
        Sidebar = "侧栏（仅导航）", Diagnostics = "诊断（非修复）",
        Language = "界面语言（不改模型回复）", SettingsCategories = "先区分设置范围", ModelPicker = "选模型（不代表可用）",
        LastDay = "最近24小时（非自然日）", RecentRequests = "最近请求（非全部）",
        NoRequests = "暂无最近请求，不等于没有历史记录。", RequestLog = "查看日志（仅已有记录）",
        Up = "上移（仅顺序）", Down = "下移（仅顺序）"
    });

    internal static IReadOnlyList<InterfaceLanguage> Options { get; } = Array.AsReadOnly(new[] { Chinese, Classical, Dragon });
    internal static InterfaceLanguage Resolve(string? id) => Options.FirstOrDefault(option => option.Id == id) ?? Chinese;
}

internal sealed record InterfaceText
{
    public string Home { get; init; } = "首页";
    public string Routes { get; init; } = "路由";
    public string Connections { get; init; } = "连接";
    public string Providers { get; init; } = "供应商";
    public string Projects { get; init; } = "项目";
    public string Skills { get; init; } = "技能";
    public string Search { get; init; } = "搜索";
    public string Keys { get; init; } = "Key";
    public string Usage { get; init; } = "统计";
    public string Settings { get; init; } = "设置";
    public string About { get; init; } = "关于";
    public string Appearance { get; init; } = "外观";
    public string Window { get; init; } = "窗口与启动";
    public string MemorySync { get; init; } = "记忆与同步";
    public string Sidebar { get; init; } = "侧边栏";
    public string Diagnostics { get; init; } = "诊断";
    public string Language { get; init; } = "界面语言";
    public string SettingsCategories { get; init; } = "设置分类";
    public string ModelPicker { get; init; } = "模型选择器";
    public string LastDay { get; init; } = "最近24小时";
    public string RecentRequests { get; init; } = "最近请求";
    public string NoRequests { get; init; } = "暂无最近请求";
    public string RequestLog { get; init; } = "查看请求日志";
    public string Up { get; init; } = "上移";
    public string Down { get; init; } = "下移";
}

internal sealed class InterfaceLanguagePreference(Func<Task<string?>> read, Func<string, Task> write) : INotifyPropertyChanged
{
    internal InterfaceLanguage Current { get; private set; } = InterfaceLanguage.Chinese;
    internal bool IsLoaded { get; private set; }
    internal bool IsBusy { get; private set; }
    public InterfaceText Text => Current.Text;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal async Task LoadAsync()
    {
        if (IsLoaded || IsBusy) return;
        IsBusy = true;
        try
        {
            var language = InterfaceLanguage.Resolve(await read());
            IsLoaded = true;
            Apply(language);
        }
        finally { IsBusy = false; }
    }

    internal async Task SaveAsync(string id)
    {
        var language = InterfaceLanguage.Resolve(id);
        if (!IsLoaded || IsBusy || language.Id != id || language == Current) return;
        IsBusy = true;
        try
        {
            await write(language.Id);
            Apply(language);
        }
        finally { IsBusy = false; }
    }

    private void Apply(InterfaceLanguage language)
    {
        if (language == Current) return;
        Current = language;
        PropertyChanged?.Invoke(this, new(nameof(Text)));
    }
}
