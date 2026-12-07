// @stratum:if verticalSlice
using Stratum.Ddd;

namespace {{Service}}.Api.Features;

/// <summary>
/// {{ValueObject}} (value object): its fields, its constructor and the checks of stratum.json are in Types.g.cs. This
/// file is yours: Stratum created it once and never touches it again. Its behavior goes here, as methods that return a
/// new {{ValueObject}} (a value doesn't change), and its own rules in Check.
/// </summary>
public sealed partial record {{ValueObject}}
{
    // Your own rules: a DomainException becomes a 422 with its message. For example:
    //
    // partial void Check()
    // {
    //     if (...)
    //     {
    //         throw new DomainException("{{ValueObject}} ...");
    //     }
    // }
}
// @stratum:end
