# Android browsers: PWA install and share target

Research for issue #76. Date: 2026-12-02. Docs only. No product code changed.

Labels used in this note:

- **Source**: a primary source (bug tracker, official doc, release note). It has a link.
- **User report**: a forum or community post. It is not proof.
- **Unverified**: nobody found a primary source. This is an assumption.

## Owner facts (not re-tested here)

Source: the issue text (squirrel.roosma.me v0.2.0, phone on the LAN).

- Chrome on Android: "Install app" gives a real app. Chrome first needed the Android local network permission ("Nearby devices").
- Brave on Android: the install makes only a home-screen shortcut. The app is not in the share sheet, so the D3 share flow does not work.
- Headless Chromium reports no installability errors for the live site.

## How the mechanism works

- A WebAPK is an APK that Chrome generates for an installed PWA. It lets the app appear in the app launcher and register Android intent filters for URLs in its scope. Source: [web.dev, WebAPKs on Android](https://web.dev/articles/webapks).
- web.dev names only Chrome as a browser that makes WebAPKs. For other browsers it says only "We are working on it". Same source.
- Web Share Target needs an installed web app. Source: [web.dev, Web Share Target](https://web.dev/web-share-target).
- Assumption (inference, not stated in one source): the Android share sheet lists apps that declare a SEND intent filter. A WebAPK declares intent filters. A plain shortcut is only a link to a URL in the browser and declares none. This matches the owner's Brave result.

## Per-browser table

| Browser | Install makes WebAPK or shortcut? | In share sheet? | Setting, flag or version | Sources |
|---|---|---|---|---|
| Chrome | WebAPK (owner confirmed) | Yes (owner confirmed) | None needed | Owner facts; [web.dev](https://web.dev/articles/webapks) |
| Brave | Shortcut only. Brave issue #7357 ("Investigate WebAPK's support on Brave") is open, labels `Chromium/waiting upstream`, `priority/P3`. | No (consistent with owner test; no Brave source discusses share target) | No flag or version found. Brave issues #7357, #6412 and #56133 mention none. Staff said WebAPK is "not on the priority list" (2019). A relayed 2025 post from a Brave developer says WebAPK depends on a store (Google's or Samsung's) and Brave has no plans for one. That relay is second-hand. | [#7357](https://github.com/brave/brave-browser/issues/7357), [#6412](https://github.com/brave/brave-browser/issues/6412) (closed as duplicate of #7357), [#56133](https://github.com/brave/brave-browser/issues/56133) (open, Brave 1.90, June 2026, no staff reply) |
| Firefox | Unverified. Firefox for Android has an "Install" item. User reports say it makes a shortcut. No primary source found on WebAPK. | Unlikely. Mozilla tracks Web Share Target as open: meta bug 1476515. Bug 1586158 says Gecko drops `share_target` from the manifest. Bug 1796442 proposes Android Direct Share. Current status of these bugs not re-checked. | None found | [1476515](https://bugzilla.mozilla.org/show_bug.cgi?id=1476515), [1586158](https://bugzilla.mozilla.org/show_bug.cgi?id=1586158), [1796442](https://bugzilla.mozilla.org/show_bug.cgi?id=1796442), [1807436](https://bugzilla.mozilla.org/show_bug.cgi?id=1807436) |
| Samsung Internet | WebAPK on Galaxy devices only, signed through Galaxy Store infrastructure. On other devices a shortcut. This comes from a Samsung developer forum thread (user report), not from official docs. | Yes when installed as a WebAPK (user reports in the Samsung developer forum; one old bug with `share_target` manifests was reported fixed in 14.2.1). Not tested on current versions. | A Galaxy device is needed. Not verified against current release notes. | [Samsung dev forum: non-Galaxy devices](https://forum.developer.samsung.com/t/samsung-internet-browser-and-pwa-on-not-samsung-devices/13623) (user report), [Samsung dev forum: WebAPK install bug](https://forum.developer.samsung.com/t/bug-pwa-webapk-installation-fails/7475) (user report), [Samsung blog](https://developer.samsung.com/internet/blog/en/2020/08/25/improve-device-integration-for-your-web-app-in-just-a-few-minutes) |
| Edge | User reports say a shortcut only. A 2024 news article says a Canary build added "Install". No official Microsoft source found. | Unverified. Assumed no, if it is a shortcut. | Unverified | [Microsoft Tech Community thread](https://techcommunity.microsoft.com/discussions/edgeinsiderdiscussions/edge-android-does-not-truly-install-pwa/4108248) (user report), [MSPoweruser](https://mspoweruser.com/edge-on-android-will-soon-let-you-install-a-pwa-or-create-shortcuts-for-supported-sites) (news, not primary) |
| Vivaldi | Vivaldi help says "Add Page To > Home screen > Install". Forum users say the result is a shortcut, not a WebAPK (user report). | Unverified. Assumed no. | None found | [Vivaldi help](https://help.vivaldi.com/android/progressive-web-apps-on-android/), [Vivaldi forum](https://forum.vivaldi.net/topic/117568/installing-pwas/8) (user report) |
| Opera | Unverified. No primary source found. | Unverified | Unverified | None. web.dev lists only Chrome for WebAPKs. |

## Android 17 local network permission

Source: [Android developer docs, Local network permission](https://developer.android.com/privacy-and-security/local-network-permission).

- The permission is `ACCESS_LOCAL_NETWORK`, part of the `NEARBY_DEVICES` group. This matches the "Nearby devices" prompt the owner saw in Chrome.
- Enforcement applies to apps that target Android 17 (API 37) or higher. Apps that target a lower SDK get an implicit grant. The page calls this temporary.
- The restriction sits in the networking stack and covers all networking APIs. A denied TCP connection typically times out. The page has a "Browsers" use case about detecting this with `android_getnetworkblockedreason`.
- WebView traffic inherits the permission state of the host app.
- DNS to a LAN DNS server on port 53 is exempt.
- Effect on Squirrel (inference): a browser that targets API 37 needs the grant to reach `10.0.0.206`. Without it the page, the service worker sync and the share flow time out. This applies to every browser, not only Brave. The doc does not say which target SDK each browser uses. That is unverified.
- Effect on a shortcut: a shortcut opens the browser, so the browser's permission applies. The doc says nothing more. Unverified.
- A public hostname that resolves to a public IP would not be local network traffic. The doc names "local network address". Squirrel is LAN-only by design, so this is not an option now.

## What only a device test can prove

The factory has no Android device or emulator. A device test must confirm:

1. Which result each browser makes: WebAPK or shortcut. Check the app drawer and Settings > Apps.
2. Whether "Squirrel" appears in the share sheet, in each browser, with `share_target` in the manifest.
3. Whether a hidden Brave flag exists. No source lists one. Check `brave://flags` for "WebAPK" or "install".
4. Which browsers prompt for the local network permission, and what breaks when it is denied.
5. Current behaviour of Samsung Internet, Edge, Vivaldi and Opera. The sources here are old or are user reports.

## Options for the owner (no decision)

1. **Do nothing.** Use Chrome for the share flow. Brave stays a browser for the list view only. Cost: none. Risk: the owner forgets and Brave shares fail.
2. **Hint when the browser cannot install.** On the welcome page or note page, show a hint when `navigator.brave` exists. Detection of other browsers has no stable signal (unverified). A hint cannot fix the share flow. It can only say what to do.
3. **README section "Which browser to use".** List Chrome as working, Brave as list-only, others as untested until a device test. Cost: a short doc. Needs the device test in the section above to be accurate.
4. **Android 17 permission note.** Add a short note to the README or welcome page: grant "Nearby devices" to the browser, or the LAN host times out. Applies to all browsers.
5. **Device test first.** The owner runs the five checks above, and the note is updated with real results before any of options 2 to 4.
6. **Alternatives to the share sheet** (not researched here): copy and paste into the note page, or a bookmarklet. Both are outside this ticket.
