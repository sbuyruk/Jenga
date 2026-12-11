namespace Jenga.BlazorUI.Components.Common;

public sealed record GenericTableViewState(string SearchText, int Page, int PageSize,
    string SortField = "", bool SortDescending = false);
