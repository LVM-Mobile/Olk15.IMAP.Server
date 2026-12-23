# Source and dependencies

The C# code in bridge/Reader and bridge/Profile comes from
[Olk15.Reader](https://github.com/LVM-Mobile/Olk15.Reader/tree/3662235320bcad83283a7efa2efa65d0530da3b75e16dd7a1462ee9e772b6f63),
commit 3662235320bcad83283a7efa2efa65d0530da3b75e16dd7a1462ee9e772b6f63.
See [the MIT notice](bridge/Reader/LICENSE). The files are compiled into
the native service. Local adaptations to ProfileRecovery inject a guarded
file opener and include account and block evidence in the revision.

Go module versions and checksums are in go.mod and go.sum. The Docker executable
uses go-imap, go-message and go-sasl. See the upstream notices in licenses/.
The native dependencies are declared in bridge/Bridge.csproj. MailKit is used
only by the optional interoperability check.

The separate PST executable uses [Meziantou.Framework.Email 1.0.4](https://www.nuget.org/packages/Meziantou.Framework.Email/1.0.4)
([MIT license](https://github.com/meziantou/Meziantou.Framework/blob/d3486b2ca6ebab1345aa8dfe602e216673d3cc46/LICENSE))
and MimeKit. These dependencies are restored by NuGet.
