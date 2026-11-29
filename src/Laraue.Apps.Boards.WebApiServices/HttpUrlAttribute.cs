using System.ComponentModel.DataAnnotations;
using Laraue.Apps.Boards.WebApiServices.Resources;

namespace Laraue.Apps.Boards.WebApiServices;

/// <summary>
/// An absolute http or https URL. Stricter than <see cref="UrlAttribute"/>, which also takes ftp: a URL a user saves
/// is shown to others as a link, so only web addresses are allowed - never <c>javascript:</c> or <c>data:</c>
/// (BRD-350). A null value is valid; combine with <see cref="RequiredAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class HttpUrlAttribute() : DataTypeAttribute(DataType.Url)
{
    public override bool IsValid(object? value)
    {
        return value switch
        {
            null => true,
            string url => Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps),
            _ => false,
        };
    }

    public override string FormatErrorMessage(string name)
    {
        return string.Format(ErrorMessages.InvalidHttpUrl, name);
    }
}
