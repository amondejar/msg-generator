namespace Stratum.Core.Model;

/// <summary>
/// Who can do what with an entity ("stratum access", 1.7). Null in the entity: whoever signs in can do everything, as before.
/// The service checks it, before its own code runs.
/// </summary>
public sealed record AccessSettings
{
    /// <summary>Whose each row is; null when no role is limited to its own.</summary>
    public OwnerSettings? Owner { get; init; }

    /// <summary>One per action (<see cref="AccessActions"/> and the operations). Without one: who can update every row.</summary>
    public required IReadOnlyList<AccessRuleSettings> Rules { get; init; }
}

/// <summary>
/// Whose each row is: a field of the entity compared with what the token says of the user (<see cref="Claim"/>). With a
/// reference (PlayerId), the field of the referenced row that identifies its person (<see cref="Match"/>: Email).
/// </summary>
public sealed record OwnerSettings
{
    public const string Subject = "sub";
    public const string Email = "email";
    public const string UserName = "preferred_username";

    public required string Property { get; init; }

    public string? Match { get; init; }

    /// <summary>sub (the user's id at the provider), email (verified), preferred_username or another claim of the token.</summary>
    public required string Claim { get; init; }
}

public sealed record AccessRuleSettings
{
    /// <summary>In place of a role: any signed-in user.</summary>
    public const string SignedIn = "*";

    /// <summary>read, create, update, delete, or the name of an operation (Confirm).</summary>
    public required string Action { get; init; }

    /// <summary>Without signing in; only for read.</summary>
    public bool? Public { get; init; }

    /// <summary>Roles that can do it on every row ("*": any signed-in user).</summary>
    public IReadOnlyList<string>? All { get; init; }

    /// <summary>Roles that can do it only on their own rows ("*": any signed-in user).</summary>
    public IReadOnlyList<string>? Own { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPublic => Public == true;
}

public static class AccessActions
{
    public const string Read = "read";
    public const string Create = "create";
    public const string Update = "update";
    public const string Delete = "delete";

    public static IReadOnlyList<string> Crud { get; } = [Read, Create, Update, Delete];
}
