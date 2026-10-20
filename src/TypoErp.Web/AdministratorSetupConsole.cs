using System.Text;
using TypoErp.Application.Access;

namespace TypoErp.Web;

internal static class AdministratorSetupConsole
{
    public static async Task<int> RunAsync(IServiceProvider services)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("Создание администратора требует интерактивного терминала.");
            return 1;
        }
        Console.Write("Логин первого администратора: ");
        var login = Console.ReadLine() ?? "";
        Console.Write("Пароль: ");
        var password = ReadPassword();
        Console.Write("Повторите пароль: ");
        var confirmation = ReadPassword();
        if (password != confirmation)
        {
            Console.Error.WriteLine("Пароли не совпадают.");
            return 1;
        }
        await using var scope = services.CreateAsyncScope();
        try
        {
            var result = await scope
                .ServiceProvider.GetRequiredService<IFirstAdministratorSetup>()
                .CreateAsync(login, password);
            if (result.Succeeded)
            {
                Console.WriteLine("Первый администратор создан.");
                return 0;
            }
            foreach (var error in result.Errors)
                Console.Error.WriteLine(error);
            return 1;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Provider exceptions can include connection details. Do not print them.
            Console.Error.WriteLine(
                "Не удалось завершить настройку. Проверьте доступность БД и применение миграций; перед повтором проверьте состояние сотрудников и аудита."
            );
            return 1;
        }
    }

    private static string ReadPassword()
    {
        var value = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return value.ToString();
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (value.Length > 0)
                    value.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
                value.Append(key.KeyChar);
        }
    }
}
