// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Options;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.Common;

public sealed class FunctionPublicAddressOptions
{
    public const string SectionName = "Functions";

    /// <summary>Where callers reach the public listener of the Function gateway. Empty when nobody set it.</summary>
    public string PublicUrl { get; set; } = "";
}

public sealed class FunctionPublicAddressOptionsValidator : IValidateOptions<FunctionPublicAddressOptions>
{
    public ValidateOptionsResult Validate(string? name, FunctionPublicAddressOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.PublicUrl))
            return ValidateOptionsResult.Success;

        return Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var address) &&
            (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps) &&
            address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail(
                    "Functions:PublicUrl must be an absolute HTTP(S) URL without user info, query and fragment.");
    }
}

public sealed class FunctionPublicAddress(
    IOptions<FunctionPublicAddressOptions> options
)
{
    /// <summary>
    ///     The address that the routes of the app's public handlers follow, or null when the installation has no
    ///     address for functions. It does not say that the app has a public handler or that it answers.
    /// </summary>
    public string? Of(FunctionApp app) => string.IsNullOrWhiteSpace(options.Value.PublicUrl)
        ? null
        : $"{new Uri(options.Value.PublicUrl).AbsoluteUri.TrimEnd('/')}/functions/{app.FunctionRoute}";
}
