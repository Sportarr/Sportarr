# Single Sign-On

Sportarr can send your browser to an identity provider for the sign-in. It works with OpenID Connect and with plain OAuth2. After the setup, the login page shows one button, and only the accounts on your list can sign in with it.

The setting is **Authentication Method** under **Settings > General > Security**. Choose **Single sign-on**.

Single sign-on is always required. It has no rule for local addresses. API keys keep working, so other apps and scripts need no change.

This is not the same as **External**. With External, a reverse proxy signs you in before the request reaches Sportarr. With single sign-on, Sportarr talks to the provider itself and needs no proxy for it.

## Set it up

Open Sportarr on the address that you use every day. Sportarr takes its own address from your browser at the first test, and the provider sends you back to that address. An address such as `http://localhost:1867` works only in a browser on the same computer, and the settings page says so.

1. Open **Settings > General**. Under **Security**, set **Authentication Method** to **Single sign-on**.
2. Choose the **Provider type** and enter a **Provider name**. The name is the text on the sign-in button.
3. For OpenID Connect, enter the **Issuer address**. For OAuth2, see [OAuth2](#oauth2) below.
4. At the provider, make a client for Sportarr. Register the **Redirect address** from the settings page as its redirect address.
5. Enter the **Client ID** and the **Client secret** that the provider gives you.
6. Choose **Sign in to test**. The provider opens in a new tab. Sign in there with the account that you want to use. If the provider shows an error of its own, close the tab, correct the values and choose **Sign in to test** again.
7. The tab closes when the test has passed. If your browser keeps it open, it says that the test passed, and you can close it. The settings page then shows who signed in, and that account is on the list.
8. Choose **Save Changes**.

The save signs everybody out. Your open page keeps working until you reload it. The login page then shows the button.

To turn single sign-on off, choose another **Authentication Method** and save. Every session ends with that save. The single sign-on values stay stored. To turn it on again, you need a new test sign-in. When you choose **Forms** or **Basic**, enter a username and a password in the same save. Sportarr keeps the stored ones only when they were the [second way in](#a-second-way-in).

A change of the single sign-on values is saved only after a test sign-in with the same values has passed in the last 10 minutes. A typing error then shows up in the test, and it cannot lock you out. A new **Provider name** needs no test, and neither does turning on **Also allow the username and password**.

### The issuer address

Enter the issuer exactly as the provider shows it. Sportarr reads the provider's settings from `/.well-known/openid-configuration` under the issuer address, and the provider must report the same issuer there, letter for letter. A slash at the end counts. When the two differ, the test tells you which issuer the provider reports.

### What Sportarr does at the provider

Sportarr uses the authorization code flow with PKCE and asks for the scopes `openid profile email`. It checks the ID token before it lets anyone in. The checks cover the signature against the provider's keys, the issuer, the client ID, the times and the value that ties the token to this sign-in. A token with no signature, or with a shared-secret signature, is refused.

Sportarr keeps no token. It stores the id that the provider gives the account and a name for the list.

## The list of accounts

Only an account on the list gets in. That matters with a public provider, where anybody can have an account.

An account gets on the list only by a test sign-in. Nobody can type one in.

- To add an account, choose **Sign in to test** and sign in with that account, then save. With OpenID Connect, Sportarr asks the provider to ask who signs in. Some providers then show the first account and ask only for its password. Use the provider's way to start over with another account, or sign out at the provider first. With OAuth2, switch to the other account at the provider first.
- To remove an account, remove it from the list. Then choose **Sign in to test**, sign in with an account that stays, and save. Every session ends, and everybody signs in again.
- To change to another provider, enter its values, choose **Sign in to test**, sign in there, and save. The accounts on the list belong to one provider, so the list starts again with the account of that test. Every session ends, and everybody signs in again. With OpenID Connect, another **Issuer address** is another provider. With OAuth2, another **User info address** or another **ID field** is. A new **Authorize address** or **Token address** keeps the list, and it also ends every session.

The web page works with the API key, so everybody who was signed in has seen it. Regenerate the API key after you remove an account.

## A second way in

**Also allow the username and password** makes a username and a password a second way in. The login page then shows the form under the button.

Enter the username and the password when you turn this on, also when a password is stored from before. Sportarr does not carry that password over, because it cannot tell that the login page takes it or that you still have it. There is one exception. After a change from [LDAP](ldap.md) that had its own second way in on, the password stays in use. When a password is stored and the method is not single sign-on or LDAP yet, the box starts on, so the page asks for both. The username can have 100 characters at most, and a new password 6 to 256.

A save that sets a username or a password signs everybody out, as a change of the password always does. After that, a save keeps the stored password when you leave the password field empty.

With this off, a provider that is down keeps you out. The way back in is then a change of `config.xml`. See [Locked out](#locked-out).

## OAuth2

Choose **OAuth2** for a provider that has no OpenID Connect. You enter three addresses in place of the issuer.

| Field | What it is |
|---|---|
| **Authorize address** | Where the browser goes for the sign-in |
| **Token address** | Where Sportarr trades the code for a token |
| **User info address** | Where Sportarr reads who signed in |
| **ID field** | The field of the user info answer that names the account |
| **Scopes** | Scope names with a space between them. Leave it empty when the provider needs none. |

Use an **ID field** that the person cannot change at the provider. A user name or an email address is a bad choice, because someone else can take it later.

Sportarr sends the client ID and the client secret in the body of the token request, and it asks for a JSON answer.

### Example: GitHub

On GitHub, click your profile picture, then **Settings**, **Developer settings** and **OAuth apps**. Click **New OAuth App**. Enter a name and a homepage address. Enter the **Redirect address** from Sportarr as the **Authorization callback URL**, then register the app. GitHub says to put only information that you consider public into an OAuth app, and the address of your Sportarr is part of it.

| Field | Value |
|---|---|
| **Authorize address** | `https://github.com/login/oauth/authorize` |
| **Token address** | `https://github.com/login/oauth/access_token` |
| **User info address** | `https://api.github.com/user` |
| **ID field** | `id` |
| **Scopes** | Leave it empty |

`id` is the number of the GitHub account. It stays the same when the person changes the login name.

## Provider addresses and certificates

A provider address must start with `https://`. Plain `http://` works only for a provider on your own network, such as an address that starts with `192.168.` or `10.`, or `localhost`. With plain http, the client secret and the sign-in travel with no encryption.

For plain http with a host name, Sportarr looks the name up at each sign-in. A name that also has a public address counts as public, and that holds for a global IPv6 address too. Use the IP address in the provider address then, or use https.

Sportarr checks the provider's certificate as **Certificate Validation** says. That setting shows with **Show Advanced**. With validation off, someone on the network between Sportarr and the provider could pose as the provider. A change of **Certificate Validation** needs a new test sign-in while single sign-on is on.

When the certificate does not pass the check, the test sign-in says that the secure connection to the provider failed. **System > Logs** has the cause on a line with `[SSO]`.

A provider on the same computer is the exception. For `https://localhost` or a loopback address, Sportarr accepts the certificate in every mode, as it does for every other connection to this computer.

## Reverse proxy, URL base and port

Open the settings page through your proxy when you set single sign-on up, so the **Redirect address** is the address that your browser uses. Sportarr never takes this address from a request header.

When you open Sportarr on another address later, the sign-in button first sends your browser to the stored address, and the sign-in ends there. Single sign-on gives you no session on another host name.

To move Sportarr to a new address, turn on **Also allow the username and password** first. Then open Sportarr on the new address and sign in with the password. Open the settings page, choose **Use this browser's address**, register the new **Redirect address** with the provider, sign in to test, and save. If the password is off and the old address does not work any more, see [Locked out](#locked-out).

**URL Base** and **Port Number** change the address after a restart, and no test can prove an address that does not exist yet. With single sign-on on, Sportarr saves a change of either one only while **Also allow the username and password** is on. Until the restart, Sportarr does not save a change that turns that box off. After the restart, sign in with the password and set the new address as described above.

## Locked out

If single sign-on does not work and no password works, for example because the provider is down or the address of Sportarr changed:

1. Stop Sportarr.
2. Open `config.xml` in the data directory. In Docker, that is the folder you mapped to `/config`.
3. Set the method to `None`.

    ```xml
    <AuthenticationMethod>None</AuthenticationMethod>
    ```

4. Start Sportarr and set sign-in up again. The single sign-on values are still in the file, so you need a new test sign-in. With **Also allow the username and password** on, you also enter the username and the password again.

With the method `None`, anybody who can reach Sportarr can open it. Do this on a network that you trust, and set sign-in up again right away. If a password is stored, you can use `Forms` in place of `None` and sign in with it.

## An older version of Sportarr

Sportarr 4.1.18 and older do not know single sign-on. Before you start such a version on an install that has single sign-on on, choose another **Authentication Method** in the current version and save. Keep a copy of `config.xml` too.

If you start an older version with single sign-on still on, expect this:

- It shows its own login page with a password form. It takes the stored username and password, also when **Also allow the username and password** is off.
- It follows **Authentication Required** in the way that it does for the Forms method. In a current version, single sign-on is always required.
- Whenever it writes `config.xml`, it leaves the single sign-on values out, and the method stays `sso`. A save on a settings page does that. Other actions do it too, for example a health notice that you dismiss, or an automatic update. A current version then has no provider and no list of accounts, and the username and password are off. Nobody can sign in. See [Locked out](#locked-out), then set single sign-on up again, or put your copy of `config.xml` back while Sportarr is stopped.

When you come back to a current version, every session from the time of single sign-on has ended, and those people sign in again.

## Messages on the login page

| Message | What to do |
|---|---|
| This account may not use this Sportarr. | The account is not on the list. Add it with a test sign-in. |
| The sign-in ran out of time, or it was started in another browser. Try again. | A sign-in has 10 minutes. It must end in the browser that started it. |
| Sign-in was canceled. | You or the provider stopped the sign-in. Try again. |
| The sign-in provider did not answer. Try again in a moment. | Sportarr could not reach the provider. Check that the provider runs and that Sportarr can reach its address. |
| The sign-in provider refused the sign-in. | The provider did not accept the request. Check the client ID, the client secret and the redirect address at the provider. |
| The answer of the sign-in provider did not pass the checks. | Open **System > Logs**. The line with `[SSO]` gives the reason. |
| Single sign-on is not set up completely. | A value in `config.xml` is missing or breaks a rule. **System > Logs** has the reason on a line with `[SSO]`. See [Locked out](#locked-out). |
| Too many sign-ins are in progress. Try again in a few minutes. | One address gets 10 sign-in steps in 5 minutes. A sign-in takes two or three, and a try with the password takes one. Wait, then try again. |

The login page has two more messages that do not come from single sign-on. They are on the [Troubleshooting](../troubleshooting.md#login-page) page.

## Limits

- One provider at a time.
- No rules on groups or roles. The list of accounts decides.
- Sign Out ends the Sportarr session. It does not sign you out at the provider.
- The first-run guide does not offer single sign-on. Set it up in **Settings > General**.
