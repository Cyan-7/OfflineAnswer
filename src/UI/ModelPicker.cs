namespace OfflineAnswer;

internal sealed record ModelChoiceItem(
	string Id,
	string Name,
	string SourceLabel,
	bool IsOnline,
	bool IsSelected,
	bool IsEnabled,
	AppSettings TargetSettings);

internal sealed class ModelPicker(
	Func<AppSettings> current,
	Func<bool> busy,
	Func<AppSettings, string?> apply,
	Action<bool, string?> manage)
{
	private readonly HashSet<ModelPopupWindow> openPopups = [];

	internal bool IsMenuOpen => openPopups.Count > 0;
	internal AppSettings Current => current();
	internal bool IsBusy => busy();
	internal string Label => Current.OnlineMode ? $"在线 · {Current.OnlineModel}" : "本机 · " + Current.ActiveModelProfile.Name;
	internal string? Select(AppSettings choice) => busy() ? "任务进行中，请稍后切换。" : apply(choice);
	internal void OpenManage(bool online, string? error = null) => manage(online, error);
	internal event Action? Changed;
	internal void Refresh() => Changed?.Invoke();

	internal void TrackPopup(ModelPopupWindow popup) => openPopups.Add(popup);
	internal void UntrackPopup(ModelPopupWindow popup) => openPopups.Remove(popup);

	internal static IReadOnlyList<ModelChoiceItem> BuildOptions(
		AppSettings state,
		bool enabled,
		string? overrideOnlineModel = null)
	{
		var items = new List<ModelChoiceItem>(state.Models.Length + 1);
		foreach (var model in state.Models)
		{
			bool selected = !state.OnlineMode
				&& string.Equals(state.ActiveModel, model.File, StringComparison.OrdinalIgnoreCase);
			items.Add(new ModelChoiceItem(
				Id: "local:" + model.File,
				Name: model.Name,
				SourceLabel: "本机",
				IsOnline: false,
				IsSelected: selected,
				IsEnabled: enabled,
				TargetSettings: state with { OnlineMode = false, ActiveModel = model.File }));
		}

		string onlineModel = string.IsNullOrWhiteSpace(overrideOnlineModel)
			? state.OnlineModel
			: overrideOnlineModel.Trim();
		string normalizedUrl = AppSettings.TryNormalizeBaseUrl(state.OnlineBaseUrl, state.AllowLocalHttp, out string norm, out _)
			? norm
			: state.OnlineBaseUrl;
		items.Add(new ModelChoiceItem(
			Id: $"online:{normalizedUrl}|{onlineModel}",
			Name: onlineModel,
			SourceLabel: "在线",
			IsOnline: true,
			IsSelected: state.OnlineMode,
			IsEnabled: enabled,
			TargetSettings: state with { OnlineMode = true }));

		return items;
	}
}
