using System.Text;
using Lab.Gateway.Strangler;

namespace Lab.Gateway.Tests;

public sealed class TeeStreamTests
{
    [Fact]
    public async Task Every_byte_reaches_the_client_and_a_copy_is_kept_up_to_the_limit()
    {
        using var client = new MemoryStream();
        await using var tee = new TeeStream(client, 8);
        await tee.WriteAsync(Encoding.UTF8.GetBytes("abcd"));
        tee.Write(Encoding.UTF8.GetBytes("efgh"), 0, 4);

        Encoding.UTF8.GetString(client.ToArray()).ShouldBe("abcdefgh");
        Encoding.UTF8.GetString(tee.Captured.Span).ShouldBe("abcdefgh");
        tee.TooLarge.ShouldBeFalse();

        await tee.WriteAsync(Encoding.UTF8.GetBytes("i"));
        Encoding.UTF8.GetString(client.ToArray()).ShouldBe("abcdefghi");
        tee.TooLarge.ShouldBeTrue();
    }
}
