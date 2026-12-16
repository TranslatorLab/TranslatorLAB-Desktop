# Release integrity

Official update feeds are maintained by the TranslatorLab GitHub account. The app verifies signed update manifests, language catalogs and model catalogs against its embedded public key. Public verification keys cannot sign a release. The maintainer keeps signing credentials outside source control.

Do not include keys, access tokens, games or real user data in reports. For sensitive reports, request a private contact channel without including a reproduction in a public issue. Do not send passwords or keys through sponsorship messages.

Pull requests are untrusted input. Review scripts before running them. Never expose signing credentials or publish from an unreviewed workflow. Fork maintainers should choose distinct branding, generate their own signing keys and configure their own release channels.
