<div align="center">

<p>
  <a href="https://github.com/Sportarr/Sportarr/blob/main/LICENSE.md"><img src="https://img.shields.io/badge/license-GPL--v3-green?style=flat" alt="License"></a>
  <a href="https://discord.gg/YjHVWGWjjG"><img src="https://img.shields.io/discord/1427430309653123105?style=flat&logo=discord&logoColor=white&label=discord&color=7289da" alt="Discord online"></a>
</p>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./Logo/white/Sportarr-lockup-animated-white.svg">
  <img src="./Logo/black/Sportarr-lockup-animated.svg" width="360" alt="Sportarr">
</picture>

<h3>Sports PVR for Usenet and Torrents</h3>

<p>Like Sonarr &amp; Radarr, but for sports events. Monitors sports leagues, searches your indexers<br>for releases, and handles file renaming, organization, and media server integration.</p>

<p>
  <a href="https://sportarr.net"><img src="https://img.shields.io/badge/website-sportarr.net-blue?style=flat" alt="Website"></a>
  <a href="https://hub.docker.com/r/sportarr/sportarr"><img src="https://img.shields.io/badge/docker-sportarr%2Fsportarr-2496ED?style=flat&logo=docker&logoColor=white" alt="Docker"></a>
  <a href="https://hub.docker.com/r/sportarr/sportarr"><img src="https://img.shields.io/docker/pulls/sportarr/sportarr?style=flat&logo=docker&logoColor=white&label=pulls&color=2496ED" alt="Docker pulls"></a>
  <img src="https://img.shields.io/badge/arch-amd64%20%7C%20arm64-orange?style=flat" alt="Architecture">
  <a href="https://github.com/Sportarr/Sportarr/releases/latest"><img src="https://img.shields.io/github/v/release/Sportarr/Sportarr?style=flat&label=release&color=blueviolet" alt="Latest release"></a>
  <a href="https://github.com/Sportarr/Sportarr/stargazers"><img src="https://img.shields.io/github/stars/Sportarr/Sportarr?style=flat&color=yellow" alt="Stars"></a>
</p>

</div>

### Support the Project

<p>
  <a href="https://opencollective.com/sportarr"><img src="https://img.shields.io/badge/sponsor-Open%20Collective-7FADF2?style=flat&logo=opencollective&logoColor=white" alt="Sponsor"></a>
  <a href="https://ko-fi.com/sportarr"><img src="https://img.shields.io/badge/buy%20me%20a%20coffee-FF5E5B?style=flat&logo=ko-fi&logoColor=white" alt="Ko-fi"></a>
  <a href="https://sportarr.net/donate/btc"><img src="https://img.shields.io/badge/send-Bitcoin-F7931A?style=flat&logo=bitcoin&logoColor=white" alt="Bitcoin"></a>
</p>

---

![Sportarr Dashboard](docs/images/dashboard.png)

## What It Does

- Tracks events across all major sports (fighting sports, football, soccer, basketball, racing, etc.)
- Searches Usenet and torrent indexers automatically and upgrades quality when better releases appear
- Organizes files with customizable naming schemes, including multi-part events for fighting sports
- Integrates with Plex, Jellyfin, and Emby through dedicated metadata agents
- Records live events from IPTV sources with automatic scheduling (alpha)
- Fetches subtitles through Bazarr or Bazarr+ and notifies via Discord, ntfy, Apprise, webhooks, or custom scripts

## Quick Start

```yaml
version: "3.8"
services:
  sportarr:
    image: sportarr/sportarr:latest
    container_name: sportarr
    environment:
      - PUID=99
      - PGID=100
      - UMASK=022
      - TZ=America/New_York
    volumes:
      - /path/to/sportarr/config:/config
      - /path/to/data:/data
    ports:
      - 1867:1867
    restart: unless-stopped
```

Open `http://your-server-ip:1867` and follow the [Initial Setup guide](https://wiki.sportarr.net/getting-started/initial-setup/).

Not on Docker? Native builds for Windows, macOS, and Linux are on the [releases page](https://github.com/Sportarr/Sportarr/releases/latest), and Sportarr is in the TrueNAS SCALE, HexOS, and Unraid app catalogs. Full details in the [installation guide](https://wiki.sportarr.net/getting-started/installation/).

## Documentation

Everything lives on the wiki at **[wiki.sportarr.net](https://wiki.sportarr.net)**:

- [Installation](https://wiki.sportarr.net/getting-started/installation/) and [Initial Setup](https://wiki.sportarr.net/getting-started/initial-setup/)
- [Integrations](https://wiki.sportarr.net/integrations/prowlarr/): Prowlarr, Bazarr, Bazarr+, Maintainerr, Homepage, autobrr, and the media server agents
- [IPTV DVR recording](https://wiki.sportarr.net/features/iptv-dvr/)
- [Troubleshooting](https://wiki.sportarr.net/troubleshooting/)
- [Application API](https://wiki.sportarr.net/APPLICATION_API/) for tools integrating with Sportarr, and the [live metadata API explorer](https://wiki.sportarr.net/api-explorer/)
- [Building from source](https://wiki.sportarr.net/development/building/)

## Support

- [Discord](https://discord.gg/YjHVWGWjjG) - best place for quick help
- [GitHub Issues](https://github.com/Sportarr/Sportarr/issues) - bug reports and feature requests
- [GitHub Discussions](https://github.com/Sportarr/Sportarr/discussions) - general questions

## Project Activity

![Repobeats analytics](https://repobeats.axiom.co/api/embed/e53905c36a9f4ad733f63ffa19201d63ab43c890.svg)

## Star History

<picture>
   <source media="(prefers-color-scheme: dark)" srcset="assets/star-history/star-history-dark.svg" />
   <source media="(prefers-color-scheme: light)" srcset="assets/star-history/star-history-light.svg" />
   <img alt="Star History Chart" src="assets/star-history/star-history-light.svg" />
</picture>

## Contributors

Sportarr is made better by everyone who has contributed code or reported a security issue. Thank you.

<!-- Regenerated automatically by .github/workflows/contributors.yml. Lists
     code contributors (merged PRs) and security advisory credits; bots and the release account are
     excluded. Do not hand-edit the block between the markers. -->
<!-- readme: contributors,claude/-,Sportarr/- -start -->
<table>
	<tbody>
		<tr>
            <td align="center">
                <a href="https://github.com/mmmmmtasty">
                    <img src="https://avatars.githubusercontent.com/u/14114638?v=4" width="72;" alt="mmmmmtasty"/>
                    <br />
                    <sub><b>mmmmmtasty</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/BenjaminDecreusefond">
                    <img src="https://avatars.githubusercontent.com/u/180167280?v=4" width="72;" alt="BenjaminDecreusefond"/>
                    <br />
                    <sub><b>BenjaminDecreusefond</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/ohathar">
                    <img src="https://avatars.githubusercontent.com/u/6678917?v=4" width="72;" alt="ohathar"/>
                    <br />
                    <sub><b>ohathar</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/StrydeR79">
                    <img src="https://avatars.githubusercontent.com/u/3256878?v=4" width="72;" alt="StrydeR79"/>
                    <br />
                    <sub><b>StrydeR79</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/hobbithau5">
                    <img src="https://avatars.githubusercontent.com/u/73753815?v=4" width="72;" alt="hobbithau5"/>
                    <br />
                    <sub><b>hobbithau5</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/FacePlant101">
                    <img src="https://avatars.githubusercontent.com/u/3405597?v=4" width="72;" alt="FacePlant101"/>
                    <br />
                    <sub><b>FacePlant101</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/gwyden">
                    <img src="https://avatars.githubusercontent.com/u/7458118?v=4" width="72;" alt="gwyden"/>
                    <br />
                    <sub><b>gwyden</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/razzamatazm">
                    <img src="https://avatars.githubusercontent.com/u/22823590?v=4" width="72;" alt="razzamatazm"/>
                    <br />
                    <sub><b>razzamatazm</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/abcattell91">
                    <img src="https://avatars.githubusercontent.com/u/94864528?v=4" width="72;" alt="abcattell91"/>
                    <br />
                    <sub><b>abcattell91</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/gerrewsb">
                    <img src="https://avatars.githubusercontent.com/u/23342425?v=4" width="72;" alt="gerrewsb"/>
                    <br />
                    <sub><b>gerrewsb</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/GMAzrael">
                    <img src="https://avatars.githubusercontent.com/u/2205993?v=4" width="72;" alt="GMAzrael"/>
                    <br />
                    <sub><b>GMAzrael</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/safetyp1">
                    <img src="https://avatars.githubusercontent.com/u/33685132?v=4" width="72;" alt="safetyp1"/>
                    <br />
                    <sub><b>safetyp1</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/TRusselo">
                    <img src="https://avatars.githubusercontent.com/u/1154815?v=4" width="72;" alt="TRusselo"/>
                    <br />
                    <sub><b>TRusselo</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/cdude5464">
                    <img src="https://avatars.githubusercontent.com/u/157808172?v=4" width="72;" alt="cdude5464"/>
                    <br />
                    <sub><b>cdude5464</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/LavX">
                    <img src="https://avatars.githubusercontent.com/u/30391756?v=4" width="72;" alt="LavX"/>
                    <br />
                    <sub><b>LavX</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/nickperkins">
                    <img src="https://avatars.githubusercontent.com/u/569924?v=4" width="72;" alt="nickperkins"/>
                    <br />
                    <sub><b>nickperkins</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/owenvoke">
                    <img src="https://avatars.githubusercontent.com/u/1899334?v=4" width="72;" alt="owenvoke"/>
                    <br />
                    <sub><b>owenvoke</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/scottrobertson">
                    <img src="https://avatars.githubusercontent.com/u/68361?v=4" width="72;" alt="scottrobertson"/>
                    <br />
                    <sub><b>scottrobertson</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/afrancke">
                    <img src="https://avatars.githubusercontent.com/u/6088682?v=4" width="72;" alt="afrancke"/>
                    <br />
                    <sub><b>afrancke</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/amir-benamor">
                    <img src="https://avatars.githubusercontent.com/u/188474579?v=4" width="72;" alt="amir-benamor"/>
                    <br />
                    <sub><b>amir-benamor</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/ArjanSoetevent">
                    <img src="https://avatars.githubusercontent.com/u/83159131?v=4" width="72;" alt="ArjanSoetevent"/>
                    <br />
                    <sub><b>ArjanSoetevent</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/benjamin-decreusefond">
                    <img src="https://avatars.githubusercontent.com/u/34320855?v=4" width="72;" alt="benjamin-decreusefond"/>
                    <br />
                    <sub><b>benjamin-decreusefond</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/benjohngf">
                    <img src="https://avatars.githubusercontent.com/u/7750978?v=4" width="72;" alt="benjohngf"/>
                    <br />
                    <sub><b>benjohngf</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Donai82">
                    <img src="https://avatars.githubusercontent.com/u/99044513?v=4" width="72;" alt="Donai82"/>
                    <br />
                    <sub><b>Donai82</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/gilesw">
                    <img src="https://avatars.githubusercontent.com/u/201443?v=4" width="72;" alt="gilesw"/>
                    <br />
                    <sub><b>gilesw</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Grompert">
                    <img src="https://avatars.githubusercontent.com/u/66600522?v=4" width="72;" alt="Grompert"/>
                    <br />
                    <sub><b>Grompert</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Hypertoken">
                    <img src="https://avatars.githubusercontent.com/u/6494401?v=4" width="72;" alt="Hypertoken"/>
                    <br />
                    <sub><b>Hypertoken</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/icco">
                    <img src="https://avatars.githubusercontent.com/u/20201?v=4" width="72;" alt="icco"/>
                    <br />
                    <sub><b>icco</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/johnboes">
                    <img src="https://avatars.githubusercontent.com/u/90354483?v=4" width="72;" alt="johnboes"/>
                    <br />
                    <sub><b>johnboes</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/jpaull-nz">
                    <img src="https://avatars.githubusercontent.com/u/209406876?v=4" width="72;" alt="jpaull-nz"/>
                    <br />
                    <sub><b>jpaull-nz</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/kelly-vibe-coding">
                    <img src="https://avatars.githubusercontent.com/u/255450271?v=4" width="72;" alt="kelly-vibe-coding"/>
                    <br />
                    <sub><b>kelly-vibe-coding</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/kristofferR">
                    <img src="https://avatars.githubusercontent.com/u/481270?v=4" width="72;" alt="kristofferR"/>
                    <br />
                    <sub><b>kristofferR</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/lenaxia">
                    <img src="https://avatars.githubusercontent.com/u/6321838?v=4" width="72;" alt="lenaxia"/>
                    <br />
                    <sub><b>lenaxia</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/lustered">
                    <img src="https://avatars.githubusercontent.com/u/45863485?v=4" width="72;" alt="lustered"/>
                    <br />
                    <sub><b>lustered</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/lyrova-andy">
                    <img src="https://avatars.githubusercontent.com/u/277908091?v=4" width="72;" alt="lyrova-andy"/>
                    <br />
                    <sub><b>lyrova-andy</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/nathanjcollins">
                    <img src="https://avatars.githubusercontent.com/u/53304818?v=4" width="72;" alt="nathanjcollins"/>
                    <br />
                    <sub><b>nathanjcollins</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/niels288">
                    <img src="https://avatars.githubusercontent.com/u/26470818?v=4" width="72;" alt="niels288"/>
                    <br />
                    <sub><b>niels288</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Percentnineteen">
                    <img src="https://avatars.githubusercontent.com/u/12090180?v=4" width="72;" alt="Percentnineteen"/>
                    <br />
                    <sub><b>Percentnineteen</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Pukabyte">
                    <img src="https://avatars.githubusercontent.com/u/120460627?v=4" width="72;" alt="Pukabyte"/>
                    <br />
                    <sub><b>Pukabyte</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/schlort">
                    <img src="https://avatars.githubusercontent.com/u/6138053?v=4" width="72;" alt="schlort"/>
                    <br />
                    <sub><b>schlort</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Shafty199">
                    <img src="https://avatars.githubusercontent.com/u/311242719?v=4" width="72;" alt="Shafty199"/>
                    <br />
                    <sub><b>Shafty199</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/skjaere">
                    <img src="https://avatars.githubusercontent.com/u/183823742?v=4" width="72;" alt="skjaere"/>
                    <br />
                    <sub><b>skjaere</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/slflowfoon">
                    <img src="https://avatars.githubusercontent.com/u/94804320?v=4" width="72;" alt="slflowfoon"/>
                    <br />
                    <sub><b>slflowfoon</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/soile1991">
                    <img src="https://avatars.githubusercontent.com/u/2981939?v=4" width="72;" alt="soile1991"/>
                    <br />
                    <sub><b>soile1991</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/stormshaker">
                    <img src="https://avatars.githubusercontent.com/u/2807460?v=4" width="72;" alt="stormshaker"/>
                    <br />
                    <sub><b>stormshaker</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Stxtics">
                    <img src="https://avatars.githubusercontent.com/u/18367146?v=4" width="72;" alt="Stxtics"/>
                    <br />
                    <sub><b>Stxtics</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/zakariyavkhan">
                    <img src="https://avatars.githubusercontent.com/u/60272930?v=4" width="72;" alt="zakariyavkhan"/>
                    <br />
                    <sub><b>zakariyavkhan</b></sub>
                </a>
            </td>
		</tr>
	</tbody>
</table>
<!-- readme: contributors,claude/-,Sportarr/- -end -->

<sub>See the full <a href="https://github.com/Sportarr/Sportarr/graphs/contributors">contributor graph</a>, plus everyone helping with testing and bug reports on <a href="https://discord.gg/YjHVWGWjjG">Discord</a>.</sub>

## Sponsors

Sportarr is free and self-funded. If it saves you time, a [one-time or monthly contribution](https://opencollective.com/sportarr) keeps it moving, and every supporter shows up here.

<a href="https://opencollective.com/sportarr"><img src="https://opencollective.com/sportarr/backers.svg?width=800" alt="Backers" /></a>

<a href="https://opencollective.com/sportarr"><img src="https://opencollective.com/sportarr/sponsors.svg?width=800" alt="Sponsors" /></a>

---

<p align="center">
Sportarr is supported by:
<br/>
<br/>
<a href="https://hexos.com/">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/sponsors/hexos-white.png">
    <img src="assets/sponsors/hexos.png" width="280" alt="HexOS">
  </picture>
</a>
</p>

## License

GNU GPL v3 - see [LICENSE.md](LICENSE.md) and [COPYRIGHT.md](COPYRIGHT.md).

## Acknowledgements

Sportarr began as a fork of [Sonarr](https://github.com/Sonarr/Sonarr) in October 2025. The
application was rewritten shortly afterwards and the great majority of the code here is
original, but parts of it are still derived from Sonarr and the project would not exist
without the years of work that went into it first.

Thank you to the Sonarr Team and everyone who has contributed to Sonarr. Their copyright notices
are retained in [COPYRIGHT.md](COPYRIGHT.md), and Sportarr is released under the same GPL-3.0
license.
