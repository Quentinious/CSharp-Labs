using System.Collections.Concurrent;
using System.Diagnostics;
using Lab5.Contracts;
using RabbitMQ.Client;

namespace Csharp.Tests;

public sealed partial class Lab6StudentTests
{
    [Lab6HistoryFact]
    public async Task OneDayLinksHttpAndBothAmqpHopsToTheBarrier()
    {
        await StartTeachersAsync();
        var id = Guid.NewGuid();
        var completionId = new DayCompleted(id, 0).MessageId;
        var spans = new ConcurrentQueue<Activity>();
        var deliveryFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is RabbitMQActivitySource.PublisherSourceName
                or RabbitMQActivitySource.SubscriberSourceName or "Lab6.Student.Completion" or "Lab6.History.Consumer",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span =>
            {
                spans.Enqueue(span);
                if (span.Kind == ActivityKind.Consumer && Equals(completionId, span.GetTagItem("messaging.message.id")))
                {
                    deliveryFinished.TrySetResult();
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        await using var checkpoint = await OpenStudentAsync(id, days: 1);
        await using var completion = await StartCompletionAsync(id);
        using var client = new HttpClient();
        using var day = new Activity("TestSimulateDay").SetIdFormat(ActivityIdFormat.W3C).Start();
        day.TraceStateString = "lab6=test";
        var student = TrackedStudent(id, checkpoint, completion, client, AttendAll());
        await student.SimulateDayAsync(Token);
        await deliveryFinished.Task.WaitAsync(Token);

        var lessonId = new LessonRecorded(id, 0, Lab6HistorySamples.Outcome(Subject.English)).MessageId;
        var lessonPublish = FindMessage(ActivityKind.Producer, lessonId);
        var lessonDelivery = FindMessage(ActivityKind.Consumer, lessonId);
        var completionPublish = FindMessage(ActivityKind.Producer, completionId);
        var completionDelivery = FindMessage(ActivityKind.Consumer, completionId);
        var wait = Assert.Single(spans, span => span.DisplayName == "WaitForDayCompleted");
        var save = Assert.Single(spans, span => span.DisplayName == "Save lesson and check day" &&
            span.ParentSpanId == lessonDelivery.SpanId);

        Assert.Equal(day.TraceId, lessonPublish.TraceId);
        Assert.Equal(day.SpanId, wait.ParentSpanId);
        Assert.Equal("lab6=test", AssertLinked(lessonDelivery, lessonPublish).TraceState);
        Assert.Equal(lessonDelivery.TraceId, completionPublish.TraceId);
        Assert.Equal(lessonDelivery.SpanId, completionPublish.ParentSpanId);
        AssertLinked(completionDelivery, completionPublish);
        AssertLinked(wait, completionDelivery);
        Assert.Contains(save.Events, item => item.Name == "history.postgresql.committed");
        Assert.Equal(true, save.GetTagItem("day.completed"));
        Assert.Contains(completionDelivery.Events, item => item.Name == "amqp.ack");
        Assert.Contains(day.Events, item => item.Name == "student.checkpoint.day_committed");

        Activity FindMessage(ActivityKind kind, string messageId) => Assert.Single(spans, span =>
            span.Kind == kind && Equals(messageId, span.GetTagItem("messaging.message.id")));
    }

    private static ActivityContext AssertLinked(Activity activity, Activity original)
    {
        var link = Assert.Single(activity.Links);
        Assert.Equal(original.TraceId, link.Context.TraceId);
        Assert.Equal(original.SpanId, link.Context.SpanId);
        Assert.NotEqual(original.SpanId, activity.ParentSpanId);
        return link.Context;
    }
}
