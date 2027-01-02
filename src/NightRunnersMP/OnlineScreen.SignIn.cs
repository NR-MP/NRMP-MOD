#if GAME_ONLINE
using System;
using NightRunnersMP.Shared;
using PlanetJem.Input;
using PlanetJem.UI.Hints;
using UnityEngine;
using Il2CppList = Il2CppSystem.Collections.Generic;

namespace NightRunnersMP;

// comes before the server list while this game has no website account
internal static partial class OnlineScreen
{
    private const float CarriedPressSeconds = 0.4f;
    // the website refuses longer ones
    private const int MaxAccountName = 20;
    private const string RulesPage = "/terms.html";

    // until the game closes. test games go straight to the servers unless they ask for this screen
    private static bool _guest = Environment.GetEnvironmentVariable("NRMP_TEST") != null && Environment.GetEnvironmentVariable("NRMP_TEST_SIGNIN") == null;
    private static float _signInSince;

    private static bool SignInFirst
    {
        get
        {
            if (_guest || ServerList.DefaultUrl.Length == 0)
                return false;
            Account.Check();
            return !Account.SignedIn;
        }
    }

    private static string Website => new Uri(ServerList.DefaultUrl).Host;

    private static string SignInText()
    {
        var problem = Account.Problem.Length > 0 ? $"{Account.Problem}\n\n" : "";
        if (Account.NeedsName)
            return Account.Naming ? "Making your account"
                : $"{problem}Signed in\n\nPick the name other players see.\nMaking the account means you agree\nto the rules on {Website}";
        if (!Account.Linking)
            return $"{problem}Sign in with your NRMP account\n\nYour browser opens {Website}\nand you sign in there.\nGuests can play, but their races\ndon't count on the website.";
        return Account.Code.Length == 0 ? $"Asking {Website} for a sign-in code\n\nYour browser opens once it answers.\nA slow connection can take a minute."
            : $"Continue signing in through your browser\n\nApprove this game if the website shows\n\n{Account.Code}";
    }

    private static void SignInHints(Il2CppList.List<UIHintAction> hints)
    {
        if (Account.NeedsName)
        {
            if (Account.Naming)
                return;
            Add(hints, "Pick name", InputActionId.NavConfirm, () => Ask("Your name", "", MaxAccountName, name => Account.Name(name, Say)));
            Add(hints, "Rules", InputActionId.NavActionY, () => Account.OpenBrowser(ServerList.DefaultUrl + RulesPage));
        }
        else if (Account.Linking)
        {
            if (Account.Code.Length > 0)
                Add(hints, "Open again", InputActionId.NavConfirm, () => Account.OpenBrowser(Account.Url));
            Add(hints, "Cancel", InputActionId.NavActionW, Account.CancelLink);
            return;
        }
        else
        {
            Add(hints, "Sign in", InputActionId.NavConfirm, () =>
            {
                // the press that opened the page still counts here
                if (Time.unscaledTime - _signInSince > CarriedPressSeconds)
                    Account.Link(Say);
            });
        }
        Add(hints, "Play as guest", InputActionId.NavActionX, () => _guest = true);
    }
}
#endif
