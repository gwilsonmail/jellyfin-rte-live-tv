## Jellyfin 12 repository

Add this URL under Dashboard → Plugins → Repositories:

https://raw.githubusercontent.com/gwilsonmail/jellyfin-rte-live-tv/main/manifest.json

Install RTÉ Live TV from the catalog and restart Jellyfin. Playback is experimental and unverified.

# RTÉ Live TV for Jellyfin

Experimental Jellyfin plugin for RTÉ One, RTÉ2, RTÉjr and RTÉ News. It creates an M3U tuner and XMLTV guide on startup. It reads programme listings from the RTÉ schedule feed on ThePlatform and attempts to resolve the current programme's live media through RTÉ's anonymous player session.

## Status

The schedule endpoint returned listings during development. Builds compile against Jellyfin 10.11 and 12. Playback remains unverified. The RTÉ player configuration endpoint returned a Cloudflare challenge from the development environment. The plugin supports HTTPS live HLS, including standard AES-128 and SAMPLE-AES with identity-format HTTPS key URIs handled by Jellyfin’s ffmpeg. It reports an error for other encryption methods or key formats. DRM licences are unsupported. Actual playback remains unverified. A separate audio rendition is not supported by the initial implementation.

RTÉ may change these interfaces or require a different playback flow. Access depends on RTÉ's rights and service conditions. The VPN alone does not guarantee playback.

## Install manually

1. Check the Jellyfin server version under Dashboard > General. Choose the matching 10.11 or 12 archive.
2. Extract its contents into a new folder named `RTÉ Live TV_0.1.0.0` under Jellyfin's `/config/plugins` directory. The archive contains the DLL and meta.json at its root. On Docker, use the host folder mounted at `/config`, or copy into the container's existing plugins directory.
3. Restart Jellyfin. The plugin registers its own tuner and guide and queues a guide refresh. Look under Dashboard > Live TV for RTÉ (plugin).
4. If the server is configured with a proxy, update the routing rules below before refreshing the guide. Inspect Jellyfin logs for messages beginning with RTÉ if playback fails. Avoid sharing URLs containing `key=` or signed stream URLs.

## Ireland proxy

In the existing Squid configuration, add these exact hosts to the existing `acl rte dstdomain` line, then restart the routing proxy.

```text
feed.entertainment.tv.theplatform.eu link.eu.theplatform.com
```

The existing `.rte.ie` and `.rasset.ie` rules cover RTÉ hosts. A media CDN may use another hostname. If playback reaches a different CDN, inspect the routing logs and add the specific hostname to the Ireland ACL after identifying it. Shared CDN domains should not be routed wholesale. Ensure Jellyfin's proxy settings and local address exclusions remain configured.

## Browser routing guide

See [Selective browser routing through a NAS](docs/selective-browser-routing.md) for DNS and media paths, PAC and Squid examples, and verification steps.

## Build

Use .NET SDK 9 for Jellyfin 10.11 or SDK 10 for Jellyfin 12.

```sh
dotnet build RteLiveTv.csproj -c Release
dotnet build RteLiveTv.csproj -c Release -p:JellyfinVersion=12
```

The DLL is under `bin/Release/net9.0` or `bin/Release/net10.0`. The Jellyfin host supplies its own dependencies.

## Licence and credits

GPL-3.0. The Live TV registration design is adapted from [BBC iPlayer Live TV](https://github.com/tescophil/jellyfin-plugin-bbc-livetv) by tescophil. The RTÉ player interface investigation referenced the [Catch-up TV & More RTÉ module](https://github.com/Catch-up-TV-and-More/plugin.video.catchuptvandmore/blob/master/resources/lib/channels/ie/rte.py), licensed GPL-2.0-or-later. RTÉ and programme metadata belong to their respective owners. This project is unaffiliated with RTÉ or Jellyfin.
