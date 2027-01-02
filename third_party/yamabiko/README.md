<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="gui/docs/cover-dark.png">
    <img src="gui/docs/cover.png" alt="yamabiko: やまびこ、みちびく！ (Yamabiko, michibiku!)" width="100%">
  </picture>
</p>

**English** | [日本語](README.ja.md)

# yamabiko

**A VPN app that stays fast when the network does not, and sends each connection where you want it.** yamabiko
takes your traffic to a server of your own through [tsubasa](https://github.com/AFK-in-RL/tsubasa), which
rebuilds lost packets instead of waiting for them. What goes there and what goes straight out is up to you: by
site, by country, by program.

![The panel: the server in use as a station sign, the other servers, and the routes to each](gui/docs/service.png)

## Install

Everything is in the [latest release](https://github.com/AFK-in-RL/yamabiko/releases/latest).

| | take | then |
|---|---|---|
| **Windows** 10, 11 | `…-windows-amd64.zip` | unpack it, open `yamabiko_gui.exe` |
| **macOS** | `…-macos-panel.zip` | open `Yamabiko.app` ([the first time](docs/systems.md#macos)) |
| **Linux**, with a desktop | `…-linux-amd64-panel.tar.gz` | unpack it, open `yamabiko_gui` |
| **Linux**, without one | `…-linux-amd64.tar.gz` | [from the command line](#without-the-panel) |
| **OpenWrt** routers | `…-linux-amd64.tar.gz` | [a page of its own](docs/openwrt.md) |
| **Android** 8 and later | `…-android-arm64.apk` | open it; a preview |
| **iPhone**, **iPad** | `yamabiko-vpn-unsigned.ipa` | [has to be signed](docs/systems.md#iphone-and-ipad); a preview |

For an ARM processor take `arm64` in place of `amd64`. FreeBSD has an archive too.

## Get started

**1. A server.** On a Linux server, as root, run
[`tsubasa-tun`](https://github.com/AFK-in-RL/tsubasa/releases/latest):

```sh
export TSUBASA_PASSWORD='a long random secret'
tsubasa-tun -mode server -tun-addr 10.9.0.1/24 -gateway -fec -streams -multi
```

and once more with `-link` and the server's address, which prints a link and ends:

```sh
tsubasa-tun -mode server -tun-addr 10.9.0.1/24 -gateway -fec -streams -multi -link 203.0.113.5
```

**2. The link.** Paste it into the panel, choose your country if its sites are to stay outside the tunnel, and
press **Start service**.

Now everything goes through your server, but for what your country has.
[Running a server](https://github.com/AFK-in-RL/tsubasa/blob/main/docs/server.md) has the rest: starting with
the machine, passwords for others, updates.

## What you can do with it

- **Choose what goes where.** Rules by site, by published list, by country, by program, by port. Try a
  connection against them before you save. [Routing](docs/routing.md)
- **Block adverts and trackers.** One setting, for every program and for the devices behind it.
- **Use several servers at once.** Video by one, work by another, and of several always the nearest.
- **Be asked first.** A program's new connection waits until you have said yes. Useful for an AI agent.
- **Serve the whole home.** The TV and the console go through it too, with nothing installed on them.
  [For all devices at home](docs/home.md)
- **Reach your own machines.** `http://nas.internal` works from anywhere, without opening a port.
  [Your own machines](https://github.com/AFK-in-RL/tsubasa/blob/main/docs/machines.md)
- **See what your programs do.** What each is connected to, by which way, and why.
- **Get through difficult networks**, where UDP is slowed, cut or blocked.
  [Difficult networks](https://github.com/AFK-in-RL/tsubasa/blob/main/docs/difficult-networks.md)
- **Update at a click**, your servers included.

## Without the panel

```sh
echo 'tsubasa://…' | yamabiko -config yamabiko.toml -init -home jp   # writes the configuration; -home is your country
sudo yamabiko -config yamabiko.toml                                  # runs it
sudo yamabiko -config yamabiko.toml -install                         # or makes it a service that starts with the system
```

On Windows the same in a terminal opened as Administrator, without `sudo`.
[`yamabiko.example.toml`](yamabiko.example.toml) is a configuration with every setting there is, each
with a line on what it does.

Without administrator rights yamabiko can be a [local proxy](docs/home.md#as-a-proxy) instead. A proxy
sends all it is given through the tunnel, and has no rules.

## Documentation

| | |
|---|---|
| [The panel](docs/panel.md) | what is on each page |
| [Routing](docs/routing.md) | rules, lists, several servers, and why something went where it did |
| [Settings](docs/settings.md) | every setting, what it does and what it is if you leave it out |
| [Systems](docs/systems.md) | Windows, macOS, Linux, Android, iPhone, FreeBSD: installing it, and what works where |
| [For all devices at home](docs/home.md) | yamabiko as the gateway of your network, or as its proxy; [OpenWrt](docs/openwrt.md) |
| [Control](docs/control.md) | driving it from scripts |
| [Troubleshooting](https://github.com/AFK-in-RL/tsubasa/blob/main/docs/troubleshooting.md) | slow, or does not connect |
| [Changelog](https://github.com/AFK-in-RL/yamabiko/blob/main/CHANGELOG.md) | what changed |

## What works where

| | Windows | Linux | macOS | FreeBSD | Android | iPhone |
|---|---|---|---|---|---|---|
| all traffic of the device | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ |
| the panel | ✓ | ✓ | ✓ | – | ✓ | ✓ |
| rules by site, list, country, port | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ |
| rules by program | ✓ | ✓ | – | – | choose which apps use it | – |
| gateway for other devices | – | ✓ | – | – | – | – |
| going as TCP where UDP is blocked | ✓ | ✓ | ✓ | – | – | – |
| start with the system | ✓ | ✓ | ✓ | – | ✓ | – |

[Systems](docs/systems.md) has the details.

## Community

Questions and talk: <https://t.me/tsubasahub>. Releases: <https://t.me/tsubasafly>. Bugs:
[issues](https://github.com/AFK-in-RL/yamabiko/issues). Security: [SECURITY.md](SECURITY.md).

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/AFK-in-RL/yamabiko/stats/stars-dark.svg">
  <img src="https://raw.githubusercontent.com/AFK-in-RL/yamabiko/stats/stars.svg" alt="yamabiko: stars and forks over time" width="100%">
</picture>

If yamabiko is useful to you, you can send USDT or USDC on Solana to
`AQ4poB1f5ur8Q2AaRPVoMwq5ZkTLGYBMy7HPe3DW3YwQ`. It is a thank-you, and buys neither support nor a licence.

## License

[PolyForm Noncommercial 1.0.0](LICENSE): the source is open to read, and free to use, change and pass on
for any noncommercial purpose. Commercial use, also inside a company, needs a licence from the author: ask in
an issue. Copies carry the licence and the notice in [NOTICE](NOTICE).

The author has published it under no other licence. A copy that says MIT, GPL or AGPL does not give those
rights. If you send a change, you agree that the author may distribute it under these and any other terms. The
libraries used keep their own licences, listed in `THIRD-PARTY-LICENSES.txt` in each release.
