// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Net.Http;

namespace NekoDrop;

internal static class PreviewSizeSelfTest
{
    internal static async Task<int> RunAsync()
    {
        const int limit = MediaHelper.MaxPreviewBytes;
        using var exact = new ByteArrayContent(new byte[limit]);
        if ((await MediaHelper.ReadPreviewBytesAsync(exact, default))?.Length != limit)
            throw new InvalidOperationException("Preview at the size limit should be accepted");

        using var stream = new MemoryStream(new byte[limit + 16384]);
        using var content = new StreamContent(stream);
        if (await MediaHelper.ReadPreviewBytesAsync(content, default) is not null || stream.Position != 0)
            throw new InvalidOperationException("Known oversized preview should be skipped before reading");

        content.Headers.ContentLength = null;
        if (content.Headers.ContentLength is not null ||
            await MediaHelper.ReadPreviewBytesAsync(content, default) is not null || stream.Position != limit + 1)
            throw new InvalidOperationException("Unknown-length preview must stop after the first excess byte");

        Console.WriteLine("PASS preview size limit for known and unknown lengths");
        return 0;
    }
}
