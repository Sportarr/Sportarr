# LDAP

Sportarr can sign people in with the accounts of a directory server. It uses LDAP version 3 with a simple bind. It was tested with OpenLDAP and LLDAP. After the setup, the login page shows a username and a password form, and only the accounts on your list can sign in with it.

The setting is **Authentication Method** under **Settings > General > Security**. Choose **LDAP**.

LDAP is always required. It has no rule for local addresses. API keys keep working, so other apps and scripts need no change. One method at a time. LDAP and [single sign-on](single-sign-on.md) cannot be on together.

## Set it up

1. Open **Settings > General**. Under **Security**, set **Authentication Method** to **LDAP**.
2. Enter the **Server address** and the **Port** of the directory server. The default **Port** is `636`.
3. Choose the **Encryption**. **LDAPS** and **StartTLS** work for any server. **None** works only for a server on your own network. See [Encryption and certificates](#encryption-and-certificates).
4. Enter the **Bind DN** and the **Bind password** of an account that may search the directory. Leave both empty to search anonymously.
5. Enter the **Base DN**, the **User filter** and the **ID attribute**. See [The fields](#the-fields) for what each one is and for examples.
6. Under **Test sign-in**, enter the username and the password of a directory account. Choose **Test sign-in**. When the test passes, that account is on the list.
7. Choose **Save Changes**.

The save signs everybody out. The login page then shows the username and password form.

To turn LDAP off, choose another **Authentication Method** and save. Every session ends with that save. The LDAP values stay stored. To turn it on again, you need a new test sign-in. When you choose **Forms** or **Basic**, enter a username and a password in the same save. Sportarr keeps the stored ones only when they were the [second way in](#a-second-way-in).

A change of one of the eight fields is saved only after a test sign-in with the same values has passed in the last 10 minutes. A typing error then shows up in the test, and it cannot lock you out. Turning **Also allow the local username and password** off needs a test sign-in with the same values, and the save signs everybody out. Turning it on needs no test.

## The fields

| Field | What it is |
|---|---|
| **Server address** | The address of the directory server. A name or an IP address, with no scheme and no path. Required. |
| **Port** | The port of the server. The default is `636`. |
| **Encryption** | **LDAPS**, **StartTLS** or **None**. The default is **LDAPS**. See [Encryption and certificates](#encryption-and-certificates). |
| **Bind DN** | The name of the account that Sportarr binds with before the search. Enter it with the **Bind password**. Leave both empty to search anonymously. |
| **Bind password** | The password of the **Bind DN** account. |
| **Base DN** | The part of the directory where the search starts. Required. |
| **User filter** | The search that finds the person. `{username}` stands for the typed username. The default is `(uid={username})`. |
| **ID attribute** | The attribute whose value names the account on the list. Choose an attribute that has one value and that people cannot change themselves. An account that can change its own ID value could take the place of another. The default is `entryUUID`. |

The **User filter** must hold `{username}` at least one time. It must start with `(`, end with `)` and keep the parentheses balanced. Sportarr escapes the typed username for the filter, so a name with a `*` or a `)` cannot break the search.

The account is known by the value of the **ID attribute**, not by its name. The value should not change. The default `entryUUID` stays the same when the person changes their name.

### Examples

A directory that uses `uid` for the login name keeps the defaults.

| Field | Value |
|---|---|
| **User filter** | `(uid={username})` |
| **ID attribute** | `entryUUID` |

For Active Directory, use these values. Sportarr was not tested against Active Directory.

| Field | Value |
|---|---|
| **User filter** | `(sAMAccountName={username})` |
| **ID attribute** | `objectGUID` |

The attribute `objectGUID` holds binary bytes, so the list shows `hex:` and the bytes as hex digits. A value that is no text takes the same form. A text value that begins with `hex:` is refused.

## The list of accounts

Only an account on the list gets in. That matters when the directory holds accounts that may not use Sportarr.

An account gets on the list only by a test sign-in. Nobody can type one in.

- To add an account, enter the username and the password of that account under **Test sign-in**, choose **Test sign-in**, and save. The account shows on the list when the test passes.
- To remove an account, remove it from the list. Then choose **Test sign-in** with an account that stays, and save. Every session ends, and everybody signs in again.
- Another **Server address**, another **Base DN** or another **ID attribute** is another directory. The accounts on the list belong to one directory, so the list starts again with the account of the test. Every session ends, and everybody signs in again. A change of another field, such as the **Port**, keeps the list. A change of the **User filter** keeps the list too, but it ends every session, because the filter decides who can sign in.

The web page works with the API key, so everybody who was signed in has seen it. Regenerate the API key after you remove an account.

## A second way in

**Also allow the local username and password** makes a second way in beside the directory accounts. The local pair is the username and the password that Sportarr stores itself. The login page shows one form, and both ways in work in it.

At a sign-in, Sportarr tries the local pair first when the typed username is the local one. A local password is not sent to the directory when it is right.

Enter the username and the password when you turn this on, also when a password is stored from before. Sportarr does not carry that password over, because it cannot tell that the login page takes it or that you still have it. There is one exception. After a change from [single sign-on](single-sign-on.md) that had its own second way in on, the password stays in use. The **Local password** field then says "Leave blank to keep the current password". When a password is stored and the method is not LDAP or single sign-on yet, the box starts on, so the page asks for both. The username can have 100 characters at most, and a new password 6 to 256.

A save that sets a username or a password signs everybody out, as a change of the password always does. After that, a save keeps the stored password when you leave the password field empty.

With this off, a directory server that is down keeps you out. The way back in is then a change of `config.xml`. See [Locked out](#locked-out).

## Encryption and certificates

**LDAPS** starts TLS before Sportarr sends anything. **StartTLS** connects plain and starts TLS before the first bind. Either one works for a directory server anywhere.

**None** uses no encryption. The bind password and the typed passwords travel as plain text, and the page shows a warning. Choose **None** only for a directory server on your own network, such as an address that starts with `192.168.` or `10.`, or `localhost`. Sportarr checks the address at every connection, not only at the test. It looks the name up one time, refuses the connection when one address is public, and connects only to the addresses of that lookup. When the name has more than one address, it tries them in turn until one takes the connection, and the addresses share the 10 seconds that a connection may take. A save needs a passed test and runs no lookup of its own. Every address of the name must be a local one. Local means this computer, `10.`, `172.16.` to `172.31.`, `192.168.`, `169.254.` and the IPv6 ranges for local use. No other address counts, for example `100.64.` of a carrier or a VPN, or a global IPv6 address. A name that also has such an address is refused. Use the local IP address then, or use **LDAPS** or **StartTLS**.

Sportarr checks the directory server's certificate as **Certificate Validation** says, for **LDAPS** and **StartTLS**. That setting shows with **Show Advanced**. **Enabled** checks the certificate. **Disabled For Local Addresses** skips the check for a directory on a local address, such as an address that starts with `192.168.` or `10.`, and checks every other directory. **Disabled** skips the check for every address. With **Disabled For Local Addresses**, Sportarr looks the name up before the connection. When every address of the name is local, it connects only to those addresses, in turn until one takes the connection, and takes the certificate as it is. When one address is public, it checks the certificate. With validation off, someone on the network between Sportarr and the directory could pose as the directory. For a directory on this computer, `localhost` or a loopback address, Sportarr accepts the certificate in every mode. A change of **Certificate Validation** needs a new test sign-in while LDAP is on. When the certificate does not pass the check, the test sign-in says so.

## What Sportarr does at the directory

Sportarr binds with the **Bind DN** account, or anonymously when both bind fields are empty, and searches the **Base DN** with the **User filter**. The search must find exactly one entry. The entry must have exactly one value of the **ID attribute**. An entry with none or with more than one is refused. Then Sportarr signs in to the directory as that person, with the typed password. The name of the entry comes from the directory, never from typed text. A search that finds none, or more than one, looks like a wrong username at the login page. A refused entry gets the same answer.

Sportarr never sends an empty password or a password of spaces only. It refuses both before any contact with the directory, because a directory can answer yes to a name with no password.

The list is checked before the typed password goes out. An account that is not on the list gets the answer of a wrong password, and its password is never sent to the directory. Sportarr does not tell anybody whether the password of such an account is right.

A wrong password counts as a failed sign-in at the directory, so the directory's own lockout rules apply. Somebody who can reach the login page and knows the username of a listed account can lock that account at the directory with wrong passwords, when the directory has such a rule. Sportarr's login limit is 10 tries in 5 minutes for each client. With the second way in off, a locked account can keep the person out of Sportarr until the directory unlocks it. Keep the second way in on for an install that can be reached from outside.

Sportarr asks the directory only at the sign-in. A person whose account is disabled in the directory, or who leaves the group that the **User filter** names, stays signed in until the session ends. A session lasts 7 days, or 30 days with **Remember me**. To end such a session at once, take the account off the list.

Sportarr waits 10 seconds at most for each step at the directory. When the directory does not answer, the login page shows **The directory server did not answer. Try again in a moment.** A sign-in can take up to about 50 seconds with **LDAPS** or **None**, and about 70 seconds with **StartTLS**, when the directory answers slowly.

## Locked out

If LDAP does not work and no password works, for example because the directory server is down:

1. Stop Sportarr.
2. Open `config.xml` in the data directory. In Docker, that is the folder you mapped to `/config`.
3. Set the method to `None`.

    ```xml
    <AuthenticationMethod>None</AuthenticationMethod>
    ```

4. Start Sportarr and set sign-in up again. The LDAP values are still in the file, so you need a new test sign-in. With **Also allow the local username and password** on, you also enter the username and the password again.

With the method `None`, anybody who can reach Sportarr can open it. Do this on a network that you trust, and set sign-in up again right away. If a password is stored, you can use `Forms` in place of `None` and sign in with it.

## An older version of Sportarr

Sportarr 4.1.18 and older do not know LDAP. The section [An older version of Sportarr](single-sign-on.md#an-older-version-of-sportarr) on the single sign-on page has the details, and the same holds. Such a version shows its own login page with a password form. It takes the stored username and password, also when **Also allow the local username and password** is off. Whenever it writes `config.xml`, it leaves the LDAP values out, and the method stays `ldap`. A current version then has no server address and no list of accounts, and the second way in is off. Nobody can sign in. See [Locked out](#locked-out).

## Messages on the login page

| Message | What to do |
|---|---|
| Invalid username or password | The username or the password is wrong, or the account is not on the list, or the search did not find exactly one entry, or that entry has no single value of the **ID attribute**. Sportarr gives the same answer for all of them. |
| The directory server did not answer. Try again in a moment. | Sportarr could not reach the directory server, or the search failed. Check that the server runs and that Sportarr can reach its address. The reason is in **System > Logs** on a line with `[LDAP]`. |

The login page has two more messages that do not come from LDAP. They are on the [Troubleshooting](../troubleshooting.md#login-page) page.

## Limits

- One directory at a time.
- No groups or roles inside Sportarr. The list of accounts decides. The **User filter** can name a group.
- No Kerberos and no NTLM.
- LDAP and single sign-on cannot be on at the same time.
- Sportarr was not tested against Active Directory.