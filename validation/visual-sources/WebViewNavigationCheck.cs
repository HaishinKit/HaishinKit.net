static class WebViewNavigationCheck
{
    public static void Run(Func<Uri, Uri, bool> isAllowed)
    {
        const string remote = "https://overlay.example/";
        const string local = "http://127.0.0.1:8012/overlay";
        const string localHttps = "https://[::1]/";
        (string Target, string Origin, bool Expected)[] cases =
        [
            (remote, remote, true),
            ("https://cdn.example:8443/widget.js", remote, true),
            ("http://overlay.example/", remote, false),
            (remote, "http://overlay.example/", false),
            ("file:///tmp/fixture", remote, false),
            (remote, "ftp://overlay.example/", false),
            ("data:text/plain,example", remote, false),
            ("relative", remote, false),
            (remote, "relative", false),
            ("https://user@overlay.example/", remote, false),
            (remote, "https://user@overlay.example/", false),
            (local, local, true),
            ("http://127.0.0.1:8012/other?value=1", local, true),
            ("https://[::1]:443/other", localHttps, true),
            ("http://localhost/", "http://localhost:80/", true),
            ("http://127.0.0.1:8013/", local, false),
            ("http://localhost:8012/", local, false),
            ("https://127.0.0.1:8012/", local, false),
            ("http://user@127.0.0.1:8012/", local, false),
            (local, "http://user@127.0.0.1:8012/", false),
            ("ftp://localhost/", "ftp://localhost/", false),
            (local, remote, false),
            (remote, local, false),
            (localHttps, remote, false),
            (remote, localHttps, false)
        ];
        foreach (var (target, origin, expected) in cases)
        {
            var actual = isAllowed(new Uri(target, UriKind.RelativeOrAbsolute), new Uri(origin, UriKind.RelativeOrAbsolute));
            if (actual != expected)
                throw new IOException($"{isAllowed.Method.DeclaringType?.Name} returned {actual} for {origin} -> {target}");
        }
        Console.WriteLine($"PASS: {isAllowed.Method.DeclaringType?.Name} navigation policy ({cases.Length} cases)");
    }
}
