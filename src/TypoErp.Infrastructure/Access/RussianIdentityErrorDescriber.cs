using Microsoft.AspNetCore.Identity;

namespace TypoErp.Infrastructure.Access;

public sealed class RussianIdentityErrorDescriber : IdentityErrorDescriber
{
    private static IdentityError Error(string code, string description) =>
        new() { Code = code, Description = description };

    public override IdentityError DefaultError() =>
        Error(nameof(DefaultError), "Не удалось сохранить сотрудника.");

    public override IdentityError ConcurrencyFailure() =>
        Error(nameof(ConcurrencyFailure), "Данные сотрудника изменились. Повторите операцию.");

    public override IdentityError InvalidUserName(string? userName) =>
        Error(nameof(InvalidUserName), "Некорректный логин.");

    public override IdentityError DuplicateUserName(string userName) =>
        Error(nameof(DuplicateUserName), "Этот логин уже занят.");

    public override IdentityError PasswordTooShort(int length) =>
        Error(nameof(PasswordTooShort), $"Пароль должен содержать не менее {length} символов.");

    public override IdentityError PasswordRequiresNonAlphanumeric() =>
        Error(nameof(PasswordRequiresNonAlphanumeric), "Добавьте в пароль специальный символ.");

    public override IdentityError PasswordRequiresDigit() =>
        Error(nameof(PasswordRequiresDigit), "Добавьте в пароль цифру.");

    public override IdentityError PasswordRequiresLower() =>
        Error(nameof(PasswordRequiresLower), "Добавьте в пароль строчную латинскую букву.");

    public override IdentityError PasswordRequiresUpper() =>
        Error(nameof(PasswordRequiresUpper), "Добавьте в пароль заглавную латинскую букву.");

    public override IdentityError PasswordRequiresUniqueChars(int uniqueChars) =>
        Error(
            nameof(PasswordRequiresUniqueChars),
            $"Пароль должен содержать не менее {uniqueChars} различных символов."
        );
}
