using Lab5.Contracts;
using Lab5.Student;

namespace Csharp.Tests;

public sealed class Lab6DayCompletionConsumerTests
{
    private readonly Guid _id = Guid.NewGuid();

    [Fact]
    public async Task WaitCompletesOnlyWhenExpectedEventArrives()
    {
        var consumer = new DayCompletionConsumer(_id);
        consumer.BeginDay(0);
        var waiting = consumer.WaitForDayCompletedAsync(0, CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        await consumer.AcceptAsync(new DayCompleted(_id, 0), CancellationToken.None);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task EventReceivedBeforeWaitingSurvivesRetryOfSameDay()
    {
        var consumer = new DayCompletionConsumer(_id);
        consumer.BeginDay(0);
        await consumer.AcceptAsync(new DayCompleted(_id, 0), CancellationToken.None);
        consumer.BeginDay(0);
        var waiting = consumer.WaitForDayCompletedAsync(0, CancellationToken.None);
        Assert.True(waiting.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task DuplicateOfPreviousDayCannotCompleteCurrentDay()
    {
        var consumer = new DayCompletionConsumer(_id);
        consumer.BeginDay(0);
        var first = new DayCompleted(_id, 0);
        await consumer.AcceptAsync(first, CancellationToken.None);
        await consumer.AcceptAsync(first, CancellationToken.None);
        await consumer.WaitForDayCompletedAsync(0, CancellationToken.None);
        consumer.BeginDay(1);
        var waiting = consumer.WaitForDayCompletedAsync(1, CancellationToken.None);
        await consumer.AcceptAsync(first, CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        await consumer.AcceptAsync(new DayCompleted(_id, 1), CancellationToken.None);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task OtherSemesterCannotCompleteDay()
    {
        var consumer = new DayCompletionConsumer(_id);
        consumer.BeginDay(0);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            consumer.AcceptAsync(new DayCompleted(Guid.NewGuid(), 0), CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() => consumer.BeginDay(1));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(100)]
    public async Task WrongDayCannotCompleteCurrentOrFutureDay(int invalidDay)
    {
        var consumer = new DayCompletionConsumer(_id);
        consumer.BeginDay(0);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            consumer.AcceptAsync(new DayCompleted(_id, invalidDay), CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() => consumer.BeginDay(1));
        await consumer.AcceptAsync(new DayCompleted(_id, 0), CancellationToken.None);
        consumer.BeginDay(1);
        using var cancel = new CancellationTokenSource();
        var waiting = consumer.WaitForDayCompletedAsync(1, cancel.Token);
        Assert.False(waiting.IsCompleted);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task CancellationAffectsOnlyTheWaiter()
    {
        var consumer = new DayCompletionConsumer(_id);
        consumer.BeginDay(0);
        using var cancel = new CancellationTokenSource();
        var waiting = consumer.WaitForDayCompletedAsync(0, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        await consumer.AcceptAsync(new DayCompleted(_id, 0), CancellationToken.None);
        await consumer.WaitForDayCompletedAsync(0, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ConcurrentReceiveAndWaitDoNotLoseConfirmation()
    {
        var consumer = new DayCompletionConsumer(_id);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (int day = 0; day < SemesterRoutes.SemesterDays; day++)
        {
            consumer.BeginDay(day);
            var expected = new DayCompleted(_id, day);
            await Task.WhenAll(
                Task.Run(() => consumer.WaitForDayCompletedAsync(expected.Day, deadline.Token), deadline.Token),
                Task.Run(() => consumer.AcceptAsync(expected, deadline.Token), deadline.Token));
        }
    }

    [Fact]
    public async Task SubscriptionFailureUnblocksWaiterAndPreventsMorePosts()
    {
        var consumer = new DayCompletionConsumer(_id);
        consumer.BeginDay(0);
        var waiting = consumer.WaitForDayCompletedAsync(0, CancellationToken.None);
        var failure = new IOException("Тестовый обрыв подписки.");
        await consumer.ObserveSubscriptionAsync(Task.FromException(failure));
        var error = await Assert.ThrowsAsync<IOException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(failure, error.InnerException);
        Assert.Throws<IOException>(() => consumer.BeginDay(0));
    }
}
