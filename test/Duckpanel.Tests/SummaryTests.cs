namespace Duckpanel.Tests;

public class SummaryTests
{
    [Fact]
    public void DeadlineUsesRemainingMonotonicTime()
    {
        Assert.Equal(60123L, DuckpanelClient.SummaryDeadline(123, 60000));
        Assert.Equal(124L, DuckpanelClient.SummaryDeadline(123, 0.25));
    }

    [Fact]
    public void BothLaddersIncludeEachUpperBound()
    {
        void Check(bool frame, int[] bounds)
        {
            for (int i = 0; i < bounds.Length; i++)
            {
                Assert.Equal(i, DuckpanelClient.Bucket(frame, bounds[i]));
                Assert.Equal(i + 1, DuckpanelClient.Bucket(frame, bounds[i] + 1));
            }
        }
        Check(true, [4, 8, 12, 17, 25, 33, 50, 75, 100, 150, 250, 400, 700, 1000, 2000]);
        Check(false, [10, 25, 50, 100, 150, 250, 400, 600, 1000, 1500, 2500, 4000, 6000, 10000, 30000]);
    }
}
