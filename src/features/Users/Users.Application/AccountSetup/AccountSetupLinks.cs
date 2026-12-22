// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Options;

namespace Pole.Features.Users.Application.AccountSetup;

/// <summary>Reads the console origin that invitation links already use.</summary>
public sealed class AccountSetupOptions
{
    public const string SectionName = "Invitations";

    public string FrontendUrl { get; init; } = "";
}

public sealed class AccountSetupLinks(
    IOptions<AccountSetupOptions> options
)
{
    /// <summary>The console root, where the user signs in after finishing the setup.</summary>
    public string Console()
    {
        if (!Uri.TryCreate(options.Value.FrontendUrl, UriKind.Absolute, out var origin) ||
            (origin.Scheme != "http" && origin.Scheme != "https") || !string.IsNullOrEmpty(origin.UserInfo) ||
            !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment))
            throw new InvalidOperationException(
                "Invitations:FrontendUrl must be a trusted absolute HTTP(S) frontend URL.");
        return origin.AbsoluteUri.TrimEnd('/') + "/";
    }
}
