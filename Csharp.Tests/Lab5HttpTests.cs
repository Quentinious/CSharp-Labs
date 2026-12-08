using System.Net;
using System.Net.Http.Json;
using Csharp.Tests.TestDoubles;
using Lab5.Contracts;
using Lab5.Student;
using Microsoft.AspNetCore.Builder;
using HistoryHost = Lab5.History.Program;
using TeacherHost = Lab5.Teacher.Program;

namespace Csharp.Tests;

public sealed class Lab5HttpTests
{
    private static readonly Subject[] Subjects = Enum.GetValues<Subject>();

    [Fact]
    public async Task History_ReturnsYesterdayAndRejectsConflictingOrIncompleteDays()
    {
        await using var lab = await HttpLab.StartAsync();
        using var client = new HttpClient { BaseAddress = lab.HistoryUrl };
        var id = Guid.NewGuid();
        var day = new DayOutcomes(Subjects.Select(subject => new LessonOutcome(subject, true, false)).ToArray());
        var differentDay = new DayOutcomes([day.Lessons[0] with { Asked = true }, ..day.Lessons.Skip(1)]);

        using var firstDayPrevious = await client.GetAsync(SemesterRoutes.Previous(id, 0, Subject.Calculus));
        Assert.Equal(HttpStatusCode.NotFound, firstDayPrevious.StatusCode);
        using var gap = await client.PutAsJsonAsync(SemesterRoutes.Day(id, 1), day);
        Assert.Equal(HttpStatusCode.Conflict, gap.StatusCode);
        using var incomplete = await client.PutAsJsonAsync(SemesterRoutes.Day(id, 0), new DayOutcomes([day.Lessons[0]]));
        Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
        using var outOfOrder = await client.PutAsJsonAsync(SemesterRoutes.Day(id, 0), new DayOutcomes(day.Lessons.Reverse().ToArray()));
        Assert.Equal(HttpStatusCode.BadRequest, outOfOrder.StatusCode);
        using var saved = await client.PutAsJsonAsync(SemesterRoutes.Day(id, 0), day);
        using var duplicate = await client.PutAsJsonAsync(SemesterRoutes.Day(id, 0), day);
        using var conflict = await client.PutAsJsonAsync(SemesterRoutes.Day(id, 0), differentDay);
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, duplicate.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(day.Lessons[0], await client.GetFromJsonAsync<LessonOutcome>(SemesterRoutes.Previous(id, 1, Subject.Calculus)));
        using var otherSemester = await client.GetAsync(SemesterRoutes.Previous(Guid.NewGuid(), 1, Subject.Calculus));
        Assert.Equal(HttpStatusCode.NotFound, otherSemester.StatusCode);
    }

    [Fact]
    public async Task Student_ProcessesSixRulesInOrderAcrossDaysAndRetriesLostResponses()
    {
        await using var lab = await HttpLab.StartAsync(6);
        var id = Guid.NewGuid();
        var dayZero = SemesterRoutes.Day(id, 0);
        using var wire = new RecordRequests(
            new Uri(lab.TeacherUrls[Subject.Calculus], SemesterRoutes.Lesson(id, 0)),
            new Uri(lab.HistoryUrl, dayZero));
        using var client = new HttpClient(wire);
        var strategy = new StubSkipStrategy(Subjects.Select(_ => true).ToArray());
        var student = new HttpStudent(id, strategy, client, lab.HistoryUrl, lab.TeacherUrls);

        Assert.Equal(new DaySimulationResult(0, 1, 1, false), await student.SimulateDayAsync());
        strategy.Attendance = Subjects.Select(subject => subject != Subject.Programming).ToArray();
        Assert.Equal(new DaySimulationResult(1, 3, 1.5, false), await student.SimulateDayAsync());
        strategy.Attendance = Subjects.Select(_ => true).ToArray();
        Assert.Equal(new DaySimulationResult(2, 4, 4.0 / 3, false), await student.SimulateDayAsync());
        Assert.Equal(new[] { 0, 1, 2 }, strategy.CalledDays);
        Assert.Null(strategy.PreviousQuestions[(int)Subject.Programming]);

        var expectedAsked = new bool[][]
        {
            [true, false, false, false, false, false],
            [false, true, true, false, false, true],
            [true, false, true, true, true, false]
        };
        for (var day = 0; day < 3; day++)
        {
            var expectedPorts = Subjects.Select(subject => lab.TeacherUrls[subject].Port).ToList();
            if (day == 0)
            {
                expectedPorts.Insert(0, expectedPorts[0]);
            }

            var lessonPath = SemesterRoutes.Lesson(id, day);
            Assert.Equal(expectedPorts, wire.Requests.Where(request => request.Method == HttpMethod.Post &&
                request.Url.AbsolutePath == lessonPath).Select(request => request.Url.Port));

            var url = new Uri(lab.HistoryUrl, SemesterRoutes.Day(id, day));
            var saved = Assert.IsType<DayOutcomes>(await client.GetFromJsonAsync<DayOutcomes>(url));
            Assert.Equal(Subjects, saved.Lessons.Select(lesson => lesson.Subject));
            Assert.Equal(expectedAsked[day], saved.Lessons.Select(lesson => lesson.Asked));
            Assert.Equal(day == 0 ? 2 : 1, wire.Requests.Count(request => request == (HttpMethod.Put, url)));
        }

        var skip = await client.GetFromJsonAsync<LessonOutcome>(
            new Uri(lab.HistoryUrl, SemesterRoutes.Previous(id, 2, Subject.Programming)));
        Assert.Equal(new LessonOutcome(Subject.Programming, false, false), skip);
        Assert.Equal(0, lab.CalculusRandom.Remaining);
    }

    [Fact]
    public async Task TeacherOutage_LeavesYesterdayStoredAndTodayUnwritten()
    {
        await using var lab = await HttpLab.StartAsync(6);
        using var client = new HttpClient();
        var id = Guid.NewGuid();
        var student = new HttpStudent(id, new StudentStrategy(), client, lab.HistoryUrl, lab.TeacherUrls);
        await student.SimulateDayAsync();
        await lab.StopTeacherAsync(Subject.Programming);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => student.SimulateDayAsync());
        Assert.Contains(lab.TeacherUrls[Subject.Programming].Authority, error.Message);
        using var yesterday = await client.GetAsync(new Uri(lab.HistoryUrl, SemesterRoutes.Day(id, 0)));
        using var today = await client.GetAsync(new Uri(lab.HistoryUrl, SemesterRoutes.Day(id, 1)));
        Assert.Equal(HttpStatusCode.OK, yesterday.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, today.StatusCode);
    }

    [Fact]
    public async Task DependentTeacher_DistinguishesMissingYesterdayFromUnavailableHistory()
    {
        await using var lab = await HttpLab.StartAsync(2);
        using var client = new HttpClient();
        var id = Guid.NewGuid();
        var teacherUrl = lab.TeacherUrls[Subject.LinearAlgebra];
        var dayOne = new Uri(teacherUrl, SemesterRoutes.Lesson(id, 1));
        var request = new LessonRequest(true);
        using var missing = await client.PostAsJsonAsync(dayOne, request);
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        await lab.History.StopAsync();
        using var firstDay = await client.PostAsJsonAsync(new Uri(teacherUrl, SemesterRoutes.Lesson(id, 0)), request);
        Assert.Equal(new LessonOutcome(Subject.LinearAlgebra, true, false),
            await firstDay.Content.ReadFromJsonAsync<LessonOutcome>());
        using var unavailable = await client.PostAsJsonAsync(dayOne, request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
    }

    [Fact]
    public async Task Expulsion_PersistsOnlyLessonsUpToTheMissedQuestion()
    {
        await using var lab = await HttpLab.StartAsync(1);
        using var client = new HttpClient { BaseAddress = lab.HistoryUrl };
        var id = Guid.NewGuid();
        var strategy = new StubSkipStrategy(new bool[Subjects.Length]);
        var student = new HttpStudent(id, strategy, client, lab.HistoryUrl, lab.TeacherUrls);

        Assert.Equal(new DaySimulationResult(0, 0, 0, true), await student.SimulateDayAsync());
        var saved = Assert.IsType<DayOutcomes>(await client.GetFromJsonAsync<DayOutcomes>(SemesterRoutes.Day(id, 0)));
        Assert.Equal(new LessonOutcome(Subject.Calculus, false, true), Assert.Single(saved.Lessons));
        await Assert.ThrowsAsync<InvalidOperationException>(() => student.SimulateDayAsync());
        using var nextDay = await client.PutAsJsonAsync(SemesterRoutes.Day(id, 1), saved);
        Assert.Equal(HttpStatusCode.Conflict, nextDay.StatusCode);
    }

    private sealed class RecordRequests(params Uri[] lostResponses) : DelegatingHandler(new HttpClientHandler())
    {
        private readonly HashSet<Uri> _toLose = lostResponses.ToHashSet();
        public List<(HttpMethod Method, Uri Url)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!;
            Requests.Add((request.Method, url));
            var response = await base.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode && _toLose.Remove(url))
            {
                response.Dispose();
                throw new HttpRequestException("Ответ потерян после обработки запроса сервером.");
            }

            return response;
        }
    }

    private sealed class HttpLab : IAsyncDisposable
    {
        private static readonly string[] HostArgs = ["--urls", "http://127.0.0.1:0", "--Logging:LogLevel:Default", "Warning"];
        private readonly Dictionary<Subject, WebApplication> _teachers = new();
        public Dictionary<Subject, Uri> TeacherUrls { get; } = new();
        public SequenceRandomSource CalculusRandom { get; } = new(0, 1, 0);
        public WebApplication History { get; } = HistoryHost.Build(HostArgs);
        public Uri HistoryUrl => new(History.Urls.Single());

        public static async Task<HttpLab> StartAsync(int teacherCount = 0)
        {
            var lab = new HttpLab();
            try
            {
                await lab.History.StartAsync();
                Teacher[] teachers =
                [
                    new(Subject.Calculus, TeacherRule.Check50, Subject.Calculus, Subject.LinearAlgebra),
                    new(Subject.LinearAlgebra, TeacherRule.DependA, Subject.Calculus, Subject.LinearAlgebra),
                    new(Subject.DiscreteMath, TeacherRule.XorAandB, Subject.Calculus, Subject.LinearAlgebra),
                    new(Subject.Programming, TeacherRule.DependA, Subject.DiscreteMath, Subject.Programming),
                    new(Subject.Physics, TeacherRule.XorAandB, Subject.DiscreteMath, Subject.Programming),
                    new(Subject.English, TeacherRule.Check50, Subject.Calculus, Subject.LinearAlgebra)
                ];
                foreach (var teacher in teachers.Take(teacherCount))
                {
                    var random = teacher.Subject == Subject.Calculus ? lab.CalculusRandom : new SequenceRandomSource(1, 0, 1);
                    string[] args = [..HostArgs, "--HistoryUrl", lab.HistoryUrl.AbsoluteUri];
                    var app = TeacherHost.Build(args, teacher, random);
                    lab._teachers.Add(teacher.Subject, app);
                    await app.StartAsync();
                    lab.TeacherUrls.Add(teacher.Subject, new Uri(app.Urls.Single()));
                }

                return lab;
            }
            catch
            {
                await lab.DisposeAsync();
                throw;
            }
        }

        public Task StopTeacherAsync(Subject subject) => _teachers[subject].StopAsync();

        public async ValueTask DisposeAsync()
        {
            foreach (var teacher in _teachers.Values)
            {
                await teacher.DisposeAsync();
            }
            await History.DisposeAsync();
        }
    }
}
