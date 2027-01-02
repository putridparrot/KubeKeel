# Signing and notarizing the macOS app

macOS blocks a downloaded app unless it's signed with a Developer ID certificate and notarized (scanned) by Apple. The
macOS job in `.github/workflows/dotnet-desktop.yml` does both, through `tools/packaging/build-macos-app.sh`, using the
repository secrets below. A release (`v*` tag) fails without them; any other run falls back to an ad-hoc signature.

## Secrets

Needs an Apple Developer Program membership. Set these under the repository's Settings → Secrets and variables →
Actions, or with `gh secret set` as below:

| Secret | What it is |
|---|---|
| `MACOS_CERTIFICATE` | the Developer ID Application certificate and its private key: a `.p12`, base64-encoded |
| `MACOS_CERTIFICATE_PASSWORD` | the password the `.p12` was exported with |
| `APPLE_API_KEY` | an App Store Connect API key: the contents of its `.p8` file |
| `APPLE_API_KEY_ID` | that key's ID |
| `APPLE_API_ISSUER_ID` | the issuer ID, shown above the list of keys |

**The certificate.** In Keychain Access → login → My Certificates, right-click "Developer ID Application: …" → Export,
as a `.p12` with a strong password. (Not "Apple Distribution": that's for the App Store.) Then:

```
base64 -i certificate.p12 | gh secret set MACOS_CERTIFICATE
gh secret set MACOS_CERTIFICATE_PASSWORD
```

**The API key.** In [App Store Connect](https://appstoreconnect.apple.com/access/integrations/api) → Users and Access →
Integrations → App Store Connect API → Team Keys, generate a key with the Developer role. The `.p8` can only be
downloaded once. Then:

```
gh secret set APPLE_API_KEY < AuthKey_XXXXXXXXXX.p8
gh secret set APPLE_API_KEY_ID
gh secret set APPLE_API_ISSUER_ID
```

Delete the `.p12` afterwards, and keep the `.p8` somewhere safe, such as a password manager.

To try it without making a release, run the workflow by hand (Actions → KubeKeel Build → Run workflow) and download the
`KubeKeel-osx` artifact.

## Locally

On a Mac with the certificate in its keychain, save the API key as a notarytool profile once:

```
xcrun notarytool store-credentials kubekeel --key AuthKey_XXXXXXXXXX.p8 --key-id <key ID> --issuer <issuer ID>
```

Then:

```
dotnet publish src/KubeKeel.Desktop -c Release -r osx-arm64 --self-contained -p:Version=0.1.0 -o publish/osx-arm64
MACOS_SIGN_IDENTITY="Developer ID Application" NOTARY_PROFILE=kubekeel \
  tools/packaging/build-macos-app.sh publish/osx-arm64 0.1.0 osx-arm64 dist
```

Leave out `NOTARY_PROFILE` to only sign, or both to sign ad hoc.

## When it goes wrong

- **Notarization rejected**: the script prints Apple's log, which names each file and the problem.
- **The app is notarized but crashes at start**: the hardened runtime may be blocking something it needs; see
  `tools/packaging/macos/entitlements.plist`.
- **Checking a downloaded app**: `spctl -a -t exec -vv KubeKeel.app` should say `accepted` and
  `source=Notarized Developer ID`.
