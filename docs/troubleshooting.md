# Troubleshooting

Common issues and the settings that usually explain them. For anything not covered here, [Discord](https://discord.gg/YjHVWGWjjG) is the fastest route to help, and logs live under **System > Logs**.

## Downloads and imports

**Can't connect to the download client in Docker?**
Use the container name (e.g. `qbittorrent`) instead of `localhost`, and make sure both containers are on the same Docker network.

**Files not importing?**
Check that the download path is accessible from within the Sportarr container. The path your download client reports needs to be the same path Sportarr sees; if it can't be, add a remote path mapping under **Settings > Download Clients**.

**Files being moved instead of hardlinked?**
Hardlinks require the download folder and library root to be on the same filesystem (in Docker, under the same volume mount). If you want Sportarr to never move files even after seeding ends, set the download client's **Post-Import Mode** to Hardlink.

**Import says the packed archives were not extracted?**
Sportarr does not unpack archives for torrents. Point [Unpackerr](integrations/unpackerr.md) at the same download folder, or grab a release that isn't packed. Usenet downloads should be unpacked by the client's own post-processing, so check that it's enabled in SABnzbd or NZBGet. Sportarr holds a packed download as Import Pending for 30 minutes before giving up, and during that wait it never blocklists the release or removes it from the client.

**Import happened but the file was tiny or empty?**
Sportarr refuses 0-byte and still-growing files and retries until the transfer settles, so if you see this on an old version, update. With remote seedbox mirrors, give the sync tool time to finish before expecting imports.

## Drives never spin down

The full disk scan wakes every drive holding library content, and older versions ran it hourly, which is shorter than most drives' spin-down timers. The default is now 720 minutes, and upgrading applies it once to every install. If you prefer more frequent scans, lower **Disk Scan Interval** under **Settings > Download Clients**; a value you set after the upgrade is never touched again.

Day-to-day discovery does not depend on the scan. The filesystem watcher picks up changes as they happen and downloads import through the client queue, so raising the interval costs nothing on local storage. Only root folders on network shares, where the watcher cannot see writes from other machines, benefit from a shorter interval. See [Background scanning and drive activity](features/download-clients.md#background-scanning-and-drive-activity).

## Search

**Why did Sportarr not grab an event?**
Every event search leaves a record. When the newest search for an event did not grab anything, a short line under the event says what happened, for example "Searched 2h ago: every release was rejected. The most common reason was quality not allowed (14 of 15)". The line shows on the league page, in the **Missing** and **Cutoff Unmet** tabs under **Activity**, and in the manual search window. Click it to see the search history. Each search says in plain words how it ended and what you can change, how many releases were found and passed, which quality profile judged them, how each indexer answered, and why releases were rejected. The newest search also lists the releases it saw with their reasons. Sportarr keeps the last 5 searches per event for 30 days.

**A release exists on my indexer but Sportarr rejects it?**
Open the interactive search and read the rejection column. The usual suspects are the quality profile (the release's quality isn't enabled in the profile assigned to that league) and custom format scores (a format with a large negative score, like a no-release-group rule imported from movie-oriented guides, can push sports TV captures below the minimum). Sports releases often have no release group, so aggressive No-RlsGroup penalties will reject most of them.

**The same event downloaded twice?**
Background searches skip an event or part while its download is active. Choosing **Auto Search** yourself bypasses this check and can grab another release. If you see an unexpected duplicate, check the Activity page for a download that failed or was removed outside Sportarr, since that frees the event or part to be searched again.

**Nothing found for an event you can see on the tracker?**
Interactive event searches omit category filters so a release filed outside the usual sports categories can still appear. Check the rejection reasons and the league's quality profile. Automatic searches and RSS use the configured categories, so include TV/Sport (5060) and any other categories your indexer uses for sports.

**Repeated searches return the same releases?**
Sportarr reuses recent search results and preserves their indexer, release group and quality information. Matching requests to the same indexer account can also share a response within one search or RSS operation. Each configured indexer's filtering still applies. An empty or short response does not always mean the indexer has returned every matching release.

## Logs

Logs live under **System > Logs**. The main log files start with `sportarr` and hold what Sportarr did, with one summary line per event search. The decisions for each release go to separate search log files that start with `search`. Sportarr keeps up to four search log files of 5 MB each, so the main log stays small and easy to read.

When you select a log and choose **Create issue**, Sportarr builds one file for the report. It holds the recent errors, the recent warnings grouped with a count, the recent searches that did not grab, and the newest part of the log. Passwords, API keys, tokens, email addresses and public IP addresses are removed first.

## Indexers

**Indexer errors?**
Check your API keys and rate limits. Full request logs are under **System > Logs** with trace logging enabled.

## Reverse proxy

**"API routing/configuration error" toasts, or the UI half-loads?**
This almost always means the proxy is serving Sportarr's own page (or an error page) for `/api/*` requests instead of forwarding them to the app - the giveaway is the toast's description mentioning an HTML response where JSON was expected. It happens most often with a single catch-all location block that was written for a plain single-page app and never got a matching rule for `/api/`.

**Do I need to set URL Base?**
Only if Sportarr is reachable under a *subfolder* of a shared domain (e.g. `example.com/sportarr/`). Leave URL Base blank if Sportarr has its own (sub)domain and answers at the root (e.g. `sportarr.example.com/`) - that includes third-level domains. Setting URL Base to `/` has no effect either way; internally it normalizes to the same blank value.

**Minimal nginx config for Sportarr at the root of its own (sub)domain:**

```nginx
server {
    listen 443 ssl;
    server_name sportarr.example.com;

    # ssl_certificate / ssl_certificate_key / your usual TLS config here

    location / {
        proxy_pass http://sportarr:1867;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;

        # Needed for the live status hub Bazarr and similar Sonarr-style
        # consumers use (/signalr/messages); harmless to include even if
        # you don't use it.
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
    }
}
```

Because the whole domain belongs to Sportarr here, one `location /` block that proxies everything is correct - there's no separate SPA-only block to conflict with `/api/`. If you're instead putting Sportarr under a path on a domain shared with other services, give `/api/`, `/signalr/`, and the SPA path their own `location` blocks (in that order, most specific first) rather than one `location /` catching everything, and set URL Base to match the path.

**Still see errors after that?** Check that `proxy_pass` points at the container's actual network name and port (`1867`), not `localhost`, and that both containers share a Docker network - the same requirement as reaching a download client.

## Login page

**The login page says it could not find out how you sign in?**
The page asks Sportarr for the sign-in method before it shows a form or a button. This time it got no usable answer, so it shows neither. Check that Sportarr runs and that this browser can reach it, then choose **Try again**.

If the message stays while Sportarr runs, open the newest `sportarr` file in the `logs` folder of the data directory (in Docker, the folder you mapped to `/config`). A line with `[AUTH CHECK] CRITICAL ERROR` means that the check failed inside Sportarr, and the line gives the cause. With no such line, the request most likely did not get to Sportarr. Check your reverse proxy.

**The login page says the sign-out did not reach Sportarr?**
The request to sign out failed, so Sportarr can still hold the session of this browser. Choose **Try again** to send the sign-out again. Until that works, treat this browser as signed in. The Back button does not take you into Sportarr while the message shows, but a reload of the page does when the session is still good.

## External sign-in

**Locked out after an update to 4.1.17 or later?**
With Authentication Method on External, Sportarr accepts a sign-in only from an address in **Trusted proxies**. An empty list trusts nobody. A connection that skips the proxy is refused, even on your own network. The home page may still open without any data, and other pages say "External authentication required". API keys keep working.

1. Open Sportarr through your reverse proxy once, then stop Sportarr.
2. Open the newest `sportarr` file in the `logs` folder of the data directory (in Docker, the folder you mapped to `/config`). Find the line with `no trusted auth headers found from` for that moment. The address after it is the one your proxy used. Do not copy the period at the end. The address can start with `::ffff:`, and it works with or without that part. If it is a Docker gateway, read the next question before you use it.
3. Open `config.xml` in the data directory. Find the `TrustedProxies` line and replace it with this line and your address.

    ```xml
    <TrustedProxies>172.18.0.2</TrustedProxies>
    ```

4. Start Sportarr and open it through your reverse proxy.

To avoid the lockout, set **Trusted proxies** on 4.1.16 before you update. It is under **Settings > General > Security**. Open that page through your proxy and choose **Use this connection's address**. If it is a Docker gateway, read the next question before you save. Then choose **Save Changes**.

**What goes in Trusted proxies?**
The address that Sportarr sees when your proxy connects. Put a comma between several addresses. A range such as `10.0.0.0/24` works too, but it trusts every device and container in the range. List single addresses when you can.

Avoid the address of a Docker gateway. It usually ends in `.1`, such as `172.17.0.1`. Other containers that connect through a published port arrive with that address too, so they could open Sportarr without signing in. Put the proxy and Sportarr on a Docker network that you created with your own subnet. Container names do not work on Docker's default bridge network. Point the proxy at the Sportarr container name and port `1867`. Then use the address that the proxy container has on that network. Docker picks that address unless you set one, so give the container a fixed address.

If your proxy runs on the Docker host itself, the gateway can be the only address Sportarr sees. List it only if you trust everything that can reach the published port.

**Which headers does the proxy send?**
After the sign-in, your proxy must send the user name in one of these headers: `X-Forwarded-User`, `X-Auth-Request-User`, `Remote-User`, `X-Authentik-Username`, `X-Remote-User` or `X-WebAuth-User`. Without one, Sportarr refuses the connection even from a listed proxy.

Your proxy must also remove all of these headers from client requests. If it lets one through, a client can skip the sign-in.

## Single sign-on

**Locked out with single sign-on?**
If single sign-on does not work and no password works, stop Sportarr, set `AuthenticationMethod` to `None` in `config.xml` and start it again. The [Single Sign-On](features/single-sign-on.md#locked-out) page has the steps.

**The test sign-in fails?**
The settings page shows the reason under **Sign in to test**. When the provider reports another issuer, enter the issuer exactly as the message gives it. When the provider does not answer or the secure connection fails, **System > Logs** has the cause on a line with `[SSO]`.

## LDAP

**Locked out with LDAP?**
If LDAP does not work and no password works, stop Sportarr, set `AuthenticationMethod` to `None` in `config.xml` and start it again. The [LDAP](features/ldap.md#locked-out) page has the steps.

**The test sign-in fails?**
The settings page shows the reason under **Test sign-in**. The reason names what to correct, for example an address that does not answer, a certificate the server does not pass, or a search account the directory refuses. Correct the value and choose **Test sign-in** again. When the directory server does not answer, check that it runs and that Sportarr can reach its address. **System > Logs** has the cause on a line with `[LDAP]`.

## Startup

**Sportarr stops at startup and says config.xml could not be loaded?**
From 4.1.17, Sportarr does not start when it cannot load its settings. Older versions started with the default settings, which have no sign-in. The message gives the reason. For broken XML, it also gives the line and column, for example `(5, 3)`. Correct the file, or check that Sportarr can read it.

If `config.xml.backup` is in the same folder, you can restore that copy. It is the file from before the last save, so check `AuthenticationMethod` in it first. Do not delete `config.xml`. If there is no copy either, Sportarr starts with the default settings.

## IPTV DVR

**Recordings not scheduling?**
The event must be monitored, the league needs a mapped channel (or EPG/broadcaster match), and the league's **Automatic DVR scheduling** toggle must be on.

**Recording fails at startup with a connection timed out error?**
Some providers take 15 to 25 seconds to deliver the first byte of a cold stream. In **IPTV > Options > Recording > Advanced**, keep **Read Timeout** at 0 or above the slowest start you see, and raise **Max Retry Wait** if the source refuses the stream for the first few seconds.
