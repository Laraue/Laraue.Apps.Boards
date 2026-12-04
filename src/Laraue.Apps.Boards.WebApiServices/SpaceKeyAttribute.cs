using System.ComponentModel.DataAnnotations;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.WebApiServices.Resources;

namespace Laraue.Apps.Boards.WebApiServices;

/// <summary>
/// A space key: three Latin letters, see <see cref="SpaceKey"/> (BRD-398). A null value is valid; combine with
/// <see cref="RequiredAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class SpaceKeyAttribute : ValidationAttribute
{
    public override bool IsValid(object? value)
    {
        return value switch
        {
            null => true,
            string key => SpaceKey.IsValid(key),
            _ => false,
        };
    }

    public override string FormatErrorMessage(string name)
    {
        return string.Format(ErrorMessages.InvalidSpaceKey, name, SpaceKey.Length);
    }
}
