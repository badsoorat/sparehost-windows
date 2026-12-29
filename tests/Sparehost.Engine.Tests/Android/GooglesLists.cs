namespace Sparehost.Engine.Tests.Android;

/// <summary>Google's lists in small (2026-12-29): the same fields, one package of each kind that matters. The licence texts are made up.</summary>
static class GooglesLists
{
    public const string Tools = """
        <?xml version="1.0"?><sdk:sdk-repository xmlns:sdk="http://schemas.android.com/sdk/android/repo/repository2/03">
        <license id="android-sdk-license" type="text">Terms one.
        </license><license id="android-sdk-preview-license" type="text">Preview.</license>
        <channel id="channel-0">stable</channel><channel id="channel-2">dev</channel>
        <remotePackage path="emulator"><revision><major>37</major><minor>4</minor><micro>5</micro></revision><uses-license ref="android-sdk-preview-license"/><channelRef ref="channel-2"/>
          <archives><archive><complete><size>353694848</size><checksum type="sha1">353722f5ea175d007df3dab42df06b362f51bead</checksum><url>emulator-linux_x64-17302827.zip</url></complete><host-os>linux</host-os><host-arch>x64</host-arch></archive></archives></remotePackage>
        <remotePackage path="emulator"><revision><major>37</major><minor>3</minor><micro>10</micro></revision><uses-license ref="android-sdk-license"/><channelRef ref="channel-0"/>
          <archives>
            <archive><complete><size>420629851</size><checksum type="sha1">3ec739595d44092e835f006d806dd380bc8d6dd7</checksum><url>emulator-darwin_aarch64-16970787.zip</url></complete><host-os>macosx</host-os><host-arch>aarch64</host-arch></archive>
            <archive><complete><size>350068887</size><checksum type="sha1">5f7314368fc6c05c937f6991bb4106214dc389e7</checksum><url>emulator-linux_x64-16970787.zip</url></complete><host-os>linux</host-os><host-arch>x64</host-arch></archive>
            <archive><complete><size>3</size><checksum type="sha1">dddddddddddddddddddddddddddddddddddddddd</checksum><url>emulator-windows_x64-16970787.zip</url></complete><host-os>windows</host-os><host-arch>x64</host-arch></archive>
          </archives></remotePackage>
        <remotePackage path="platform-tools"><revision><major>37</major></revision><uses-license ref="android-sdk-license"/><channelRef ref="channel-0"/>
          <archives><archive><complete><size>16597626</size><checksum type="sha1">d48920e2650321710b4d15d3acd9e277d59cd55b</checksum><url>https://example.com/platform-tools.zip</url></complete><host-os>linux</host-os></archive></archives></remotePackage>
        <remotePackage path="no-sum"><revision><major>1</major></revision><uses-license ref="android-sdk-license"/><channelRef ref="channel-0"/>
          <archives><archive><complete><size>5</size><checksum type="sha1">short</checksum><url>no-sum.zip</url></complete></archive></archives></remotePackage>
        </sdk:sdk-repository>
        """;

    public static string Image(string api, string tag = "google_apis_playstore", string channel = "channel-0", string abi = "x86_64") => $"""
        <remotePackage path="system-images;android-{api};{tag};{abi}"><revision><major>14</major></revision><uses-license ref="android-sdk-license"/><channelRef ref="{channel}"/>
        <archives><archive><complete><size>1500000000</size><checksum type="sha1">c307c3301dc52635ebc78b943c39b3c377856ebc</checksum><url>{abi}-{api}.zip</url></complete></archive></archives></remotePackage>
        """;

    public static string Images(params IEnumerable<string> packages) =>
        "<r><channel id=\"channel-0\">stable</channel><channel id=\"channel-3\">canary</channel>" + string.Concat(packages) + "</r>";
}
