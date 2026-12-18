# Selective browser routing through a NAS

This guide describes browser routing using Squid, a proxy auto-configuration (PAC) file, and separate Gluetun WireGuard containers. BBC requests use the UK tunnel and RTÉ requests use the Ireland tunnel. Other websites use the browser's normal connection.

## Request path

1. Edge downloads the PAC file from the NAS. The file checks each request's hostname without requiring a DNS lookup.
2. For a matching BBC hostname, the PAC returns the NAS Squid proxy address. For other hostnames it returns DIRECT.
3. For HTTPS, Edge normally sends a CONNECT request with the destination hostname and port to Squid.
4. Squid matches the BBC domain ACL and forwards the connection to the UK Gluetun HTTP proxy. The equivalent RTÉ rule selects the Ireland proxy.
5. Gluetun sends traffic through its WireGuard tunnel to the VPN exit. The destination sees the VPN exit IP.
6. Video segments return through the tunnel, Gluetun and Squid to Edge. Edge handles playback and any required DRM licence.

~~~text
Edge -> NAS Squid -> Gluetun UK -> WireGuard -> UK exit -> BBC/CDN
Edge -> NAS Squid -> Gluetun Ireland -> WireGuard -> Ireland exit -> RTÉ/CDN
Edge -> normal connection -> other websites
~~~

HTTPS remains encrypted between the browser and the destination when using CONNECT without TLS interception. The NAS carries the traffic and can observe destination hostnames.

## How containers connect to Gluetun

### Shared network namespace

The two qBittorrent containers share the original Gluetun container's network namespace. They use its interfaces, routes and firewall. Publish their Web UI ports on Gluetun.

A Compose example for a separately managed container is

~~~yaml
services:
  qbittorrent:
    image: ghcr.io/hotio/qbittorrent:latest
    network_mode: "container:gluetun"
~~~

For services in the same Compose project, `network_mode: "service:gluetun"` can be used. These are illustrative snippets. Keep the existing volumes, environment and port settings in your actual stack.

### HTTP proxy over a Docker bridge

The LAN Squid container and the regional Gluetun containers share a Docker network. Squid connects to the Gluetun HTTP proxies on port 8888. Each Gluetun container keeps its own network namespace.

~~~text
Edge -> LAN Squid -> gluetun-uk:8888 -> UK WireGuard tunnel
                  -> gluetun-ireland:8888 -> Ireland WireGuard tunnel
~~~

Enable the HTTP proxy on each regional Gluetun service with

~~~yaml
environment:
  - HTTPPROXY=on
  - FIREWALL_INPUT_PORTS=8888
~~~

The Squid `cache_peer` and `cache_peer_access` rules select the parent. Port 8888 need not be published to the NAS LAN. Sharing a Docker bridge alone does not route traffic through a VPN.

### Verify the links

Run these read-only commands in the NAS SSH terminal

~~~sh
docker inspect --format '{{.Name}} network={{.HostConfig.NetworkMode}}' gluetun gluetun-uk gluetun-ireland qB-public-trackers qB-private-trackers lan-vpn-proxy
docker inspect --format '{{.Name}} ID={{.Id}}' gluetun gluetun-uk gluetun-ireland
~~~

A network mode beginning with `container:` points to a shared network namespace. Compare its ID with the Gluetun IDs. For bridge-connected proxies, check their Docker network membership and the Gluetun proxy logs to verify the selected route.

## DNS path

The PAC only compares hostnames. Edge can still perform independent DNS lookups, including prefetching, using its configured resolver or secure DNS settings. Those lookups may go through the desktop's normal network.

Docker resolves the Gluetun service names on the shared Docker network. Squid and Gluetun may also resolve destination names using their configured resolvers. The CONNECT hostname can be forwarded to the parent proxy. The precise upstream DNS path depends on their configuration and should be checked on the running system.

DNS resolution does not itself choose the VPN. PAC and Squid make that decision for matching requests.

## Example configuration

Replace the example NAS address 192.168.1.10, LAN subnet and Docker subnet with your own values. The example assumes the Squid and Gluetun containers share a Docker network and the Gluetun HTTP proxies are enabled on port 8888.

### PAC file

~~~javascript
function FindProxyForURL(url, host) {
    host = host.toLowerCase();
    var domains = [
        "bbc.co.uk", "bbc.com", "bbci.co.uk", "bbcfmt.hs.llnwd.net",
        "ve-cmaf-push-uk-live.akamaized.net", "vs-cmaf-push-uk-live.akamaized.net",
        "ve-hls-push-uk-live.akamaized.net", "vs-hls-push-uk-live.akamaized.net",
        "ve-cmaf-pushb-uk-live.akamaized.net", "vs-cmaf-pushb-uk-live.akamaized.net",
        "ve-hls-pushb-uk-live.akamaized.net", "vs-hls-pushb-uk-live.akamaized.net",
        "rte.ie", "rasset.ie", "feed.entertainment.tv.theplatform.eu",
        "link.eu.theplatform.com"
    ];
    for (var i = 0; i < domains.length; i++) {
        if (host === domains[i] || dnsDomainIs(host, "." + domains[i])) {
            return "PROXY 192.168.1.10:3128";
        }
    }
    return "DIRECT";
}
~~~

Serve the file from a private LAN web server, for example at http://192.168.1.10:8099/proxy.pac. In Windows, open Settings > Network & internet > Proxy, enable Use setup script and enter the URL. Applications must support the Windows proxy settings or PAC files.

### Squid routing

~~~text
http_port 3128
acl media_services src 172.19.0.0/16
acl home_lan src 192.168.1.0/24
http_access allow media_services
http_access allow home_lan
http_access deny all

acl bbc dstdomain .bbc.co.uk .bbc.com .bbci.co.uk .bbcfmt.hs.llnwd.net ve-cmaf-push-uk-live.akamaized.net vs-cmaf-push-uk-live.akamaized.net ve-hls-push-uk-live.akamaized.net vs-hls-push-uk-live.akamaized.net ve-cmaf-pushb-uk-live.akamaized.net vs-cmaf-pushb-uk-live.akamaized.net ve-hls-pushb-uk-live.akamaized.net vs-hls-pushb-uk-live.akamaized.net
acl rte dstdomain .rte.ie .rasset.ie feed.entertainment.tv.theplatform.eu link.eu.theplatform.com

cache_peer gluetun-uk parent 8888 0 no-query name=uk
cache_peer gluetun-ireland parent 8888 0 no-query name=ireland
cache_peer_access uk allow bbc
cache_peer_access uk deny all
cache_peer_access ireland allow rte
cache_peer_access ireland deny all
never_direct allow bbc
never_direct allow rte
cache deny all
access_log stdio:/dev/stdout
~~~

Publish the proxy only on the NAS LAN address, for example 192.168.1.10:3128:3128. Restrict access to trusted clients using the NAS firewall and proxy ACLs. Keep the PAC server private too. Do not forward either port from the internet.

## Verification and limitations

- Play BBC and RTÉ in a normal Edge window. Check docker logs --since 3m gluetun-uk and docker logs --since 3m gluetun-ireland for matching proxy requests.
- Visit an IP-check website outside the PAC list. It should show the desktop's normal exit connection, which could be a separate VPN.
- A desktop VPN must allow LAN access to reach the NAS. If the NAS is unreachable, matching requests may fail.
- New CDN, login or licence hostnames may fall outside the lists. Check the actual destination and update both the PAC and Squid rules when appropriate. Shared CDN domains can serve unrelated sites.
- PAC routing covers participating applications. Devices and apps that ignore proxy settings need a separate routing solution.
- Away from home, the LAN address is generally unreachable. Private remote access such as Tailscale requires additional configuration for both the PAC URL and proxy endpoint.
- Configure Docker restart policies or a Compose stack for the proxy and PAC server. Verify VPN health and routing after a reboot.
- Use the services in accordance with their terms and applicable rights.
