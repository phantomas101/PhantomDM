namespace PhantomDM.BrowserIntegration;

/// <summary>
/// PhantomDM.NativeHost — browser Native Messaging host.
/// Reads length-prefixed JSON messages from stdin, forwards validated
/// download/media/link messages to the PhantomDM app (named pipe
/// PhantomDM.MediaInbox) or spools them to %LocalAppData%\PhantomDM\inbox,
/// and replies to the extension for every message. Stdout carries ONLY the
/// protocol; diagnostics (without URLs/header values) go to stderr.
/// Exits 0 on clean EOF (browser closed the port).
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Optional overrides for testing/installers; browsers pass the
        // extension origin as an argument, which is ignored.
        string? spoolDirectory = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--spool-dir")
            {
                spoolDirectory = args[i + 1];
            }
        }

        var service = new NativeHostService(
            spoolSink: spoolDirectory is null ? null : new SpoolInboxSink(spoolDirectory));

        await using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();

        while (true)
        {
            string? message;
            try
            {
                message = await NativeMessagingProtocol.ReadMessageAsync(input).ConfigureAwait(false);
            }
            catch (NativeMessagingException ex)
            {
                // Framing is desynchronized; reply once and exit cleanly
                // instead of crash-looping inside the browser.
                await TryReplyAsync(output, $"{{\"ok\":false,\"error\":\"{ex.Message}\"}}")
                    .ConfigureAwait(false);
                return 0;
            }
            catch (IOException)
            {
                return 0;
            }

            if (message is null)
            {
                return 0; // clean EOF
            }

            string reply;
            try
            {
                reply = await service.ProcessMessageAsync(message).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"PhantomDM.NativeHost: {ex.GetType().Name}");
                reply = "{\"ok\":false,\"error\":\"Host error.\"}";
            }

            await NativeMessagingProtocol.WriteMessageAsync(output, reply).ConfigureAwait(false);
        }
    }

    private static async Task TryReplyAsync(Stream output, string reply)
    {
        try
        {
            await NativeMessagingProtocol.WriteMessageAsync(output, reply).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Browser already gone; nothing more to do.
        }
    }
}
