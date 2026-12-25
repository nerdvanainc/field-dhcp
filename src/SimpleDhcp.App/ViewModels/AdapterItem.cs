using SimpleDhcp.Core;
using SimpleDhcp.Platform;

namespace SimpleDhcp.App.ViewModels;

/// <summary>어댑터 목록의 한 줄. 값의 판단은 <see cref="MainViewModel"/>이 한다.</summary>
public sealed class AdapterItem(MainViewModel owner, AdapterInfo info) : ObservableObject
{
    internal bool Checked, Missing;
    internal string Address = "", Prefix = "24";
    /// <summary>이 어댑터의 시작이 실패한 이유. 다시 시작하거나 값을 고치면 지운다.</summary>
    internal readonly List<MessageViewModel> Errors = [];

    public AdapterInfo Info { get; internal set; } = info;
    public string Id => Info.Id;
    public string Name => Info.Name;
    public string Label => owner.Describe(Info);
    public string Tip => Info.Description.Length > 0 && Info.Description != Info.Name ? Label + "\n" + Info.Description : Label;
    public UiText L => owner.L;

    public bool IsChecked { get => Checked; set => owner.SetChecked(this, value); }
    public bool CanCheck => owner.CanEditNetwork;
    public bool IsShown => owner.IsShown(this);
    public string AddressText { get => Address; set => owner.Type(this, value ?? "", Prefix); }
    public string PrefixText { get => Prefix; set => owner.Type(this, Address, value ?? ""); }
    public bool CanEditAddress => owner.CanEditRowAddress(this);

    public string StatusText => owner.StatusOf(this);
    public bool IsRunning => owner.StateOf(Id) == SessionState.Running;
    public bool IsFailed => HasError && !owner.IsRowActive(Id);
    public string DetailText => owner.DetailOf(this);
    public bool HasDetail => DetailText.Length > 0;
    public bool HasError => Errors.Count > 0;
    public string ErrorText => string.Join("\n", Errors.Select(e => e.Text));
    public string ErrorDetail => string.Join("\n", Errors.Where(e => e.HasDetail).Select(e => e.Detail));
    public bool HasErrorDetail => ErrorDetail.Length > 0;
    public bool CanRetry => owner.CanRetry(this);

    internal void Refresh() => Raise("");

    public override string ToString() => Label;
}
