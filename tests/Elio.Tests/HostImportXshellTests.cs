using System.IO.Compression;
using System.Text;
using Elio.Core;

namespace Elio.Tests;

public sealed class HostImportXshellTests
{
    private const string Password = "p9XshellEncryptedPassword==";

    private static string Session(string protocol, string host, int port = 22) => $"""
        [CONNECTION]
        Protocol={protocol}
        Host={host}
        Port={port}
        [CONNECTION:AUTHENTICATION]
        UserName=deploy
        Password={Password}
        UserKey=my_key
        """.Replace("\r\n", "\n").Replace("\n", "\r\n");

    // As Xshell writes them since version 6: UTF-16 with its mark in front.
    private static byte[] Utf16(string text) => [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)];

    private static readonly (string Path, string Text)[] Sessions =
    [
        ("Production/Edge/web one.xsh", Session("SSH", "web.example.com", 2222)),
        ("switch.xsh", Session("TELNET", "switch.example.com", 23)),
        ("serial.xsh", Session("SERIAL", "")),
        ("folder.ini", "[State]\r\nExpanded=1"),
    ];

    private static void AssertSessions(HostLibrary library)
    {
        Assert.Equal(["web one", "switch"], library.Hosts.Select(host => host.Name));
        HostEntry web = library.Hosts[0];
        Assert.Equal(2222, web.Port);
        Assert.Equal("deploy", web.User);
        Assert.Null(web.KeyPath);
        HostGroup edge = library.Groups.Single(group => group.Id == web.GroupId);
        Assert.Equal("Edge", edge.Name);
        Assert.Equal("Production", library.Groups.Single(group => group.Id == edge.ParentId).Name);
        Assert.Equal(HostKind.Telnet, library.Hosts[1].Kind);
        Assert.DoesNotContain(Password, System.Text.Json.JsonSerializer.Serialize(library.Hosts));
    }

    [Fact]
    public void ASessionsFolderArrivesWithItsFolders() =>
        AssertSessions(HostImport.FromXshell(Sessions.Select(file => new ImportFile("Sessions/" + file.Path, Utf16(file.Text))).ToList()));

    [Fact]
    public void AnExportedFileArrivesTheSameWay()
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in Sessions)
            {
                using Stream entry = zip.CreateEntry("Xshell\\" + path.Replace('/', '\\')).Open();
                entry.Write(Utf16(text));
            }
        }

        AssertSessions(HostImport.FromXshellExport(bytes.ToArray()));
    }

    [Fact]
    public void WhatIsNotAnExportIsRefused()
    {
        Assert.Throws<ImportFormatException>(() => HostImport.FromXshellExport(Encoding.UTF8.GetBytes("hello")));
        Assert.Throws<ImportFormatException>(() => HostImport.FromXshell([new ImportFile("a.txt", [])]));
    }
}
