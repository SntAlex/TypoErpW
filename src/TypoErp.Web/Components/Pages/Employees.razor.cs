using Microsoft.AspNetCore.Components.Authorization;
using TypoErp.Application.Access;
using TypoErp.Web.Access;

namespace TypoErp.Web.Components.Pages;

public partial class Employees
{
    private IReadOnlyList<EmployeeDetails> _items = [];
    private IReadOnlyList<string> _errors = [];
    private string? _message;
    private int _page;
    private bool _hasMore,
        _busy,
        _editing,
        _enabled = true,
        _confirmDelete;
    private EmployeeDetails? _selected;
    private string _login = "",
        _password = "";
    private HashSet<EmployeePermission> _permissions = [];

    protected override Task OnInitializedAsync() => ReloadAsync();

    private async Task<AccessSession?> SessionAsync() =>
        SessionPrincipal.GetAccessSession(
            (await AuthenticationState.GetAuthenticationStateAsync()).User
        );

    private async Task ReloadAsync()
    {
        _busy = true;
        try
        {
            var result = await EmployeesService.ListAsync(await SessionAsync(), _page);
            _items = result.Items;
            _hasMore = result.HasMore;
            _errors = result.Errors;
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task PreviousAsync()
    {
        _page--;
        await ReloadAsync();
    }

    private async Task NextAsync()
    {
        _page++;
        await ReloadAsync();
    }

    private void NewEmployee()
    {
        _selected = null;
        _login = "";
        _password = "";
        _enabled = true;
        _permissions = [];
        _confirmDelete = false;
        _editing = true;
        _message = null;
        _errors = [];
    }

    private void Edit(EmployeeDetails employee)
    {
        _selected = employee;
        _login = employee.Login;
        _password = "";
        _enabled = employee.IsEnabled;
        _permissions = employee.Permissions.ToHashSet();
        _confirmDelete = false;
        _editing = true;
        _message = null;
        _errors = [];
    }

    private void CloseEditor()
    {
        _editing = false;
        _password = "";
        _confirmDelete = false;
    }

    private void SetPermission(EmployeePermission permission, bool enabled)
    {
        if (enabled)
            _permissions.Add(permission);
        else
            _permissions.Remove(permission);
    }

    private async Task SaveAsync()
    {
        _busy = true;
        try
        {
            var input = new EmployeeInput(_login, _enabled, _permissions.ToArray(), _password);
            var session = await SessionAsync();
            var result = _selected is null
                ? await EmployeesService.CreateAsync(session, input)
                : await EmployeesService.UpdateAsync(
                    session,
                    _selected.Id,
                    _selected.Version,
                    input
                );
            _password = "";
            if (!result.Succeeded)
            {
                _errors = result.Errors;
                return;
            }
            CloseEditor();
            _message = "Сотрудник сохранён.";
            await ReloadAsync();
        }
        finally
        {
            _password = "";
            _busy = false;
        }
    }

    private async Task DeleteAsync()
    {
        if (_selected is null || !_confirmDelete)
            return;
        _busy = true;
        try
        {
            var result = await EmployeesService.DeleteAsync(
                await SessionAsync(),
                _selected.Id,
                _selected.Version
            );
            if (!result.Succeeded)
            {
                _errors = result.Errors;
                return;
            }
            CloseEditor();
            _message = "Сотрудник удалён.";
            await ReloadAsync();
        }
        finally
        {
            _busy = false;
        }
    }

    private static string PermissionLabel(EmployeePermission permission) =>
        permission switch
        {
            EmployeePermission.View => "Просмотр",
            EmployeePermission.Create => "Создание",
            EmployeePermission.Edit => "Изменение",
            EmployeePermission.Delete => "Удаление",
            EmployeePermission.Synchronize => "Ручная синхронизация",
            EmployeePermission.ManageEmployees => "Управление сотрудниками",
            _ => "Неизвестное право",
        };
}
