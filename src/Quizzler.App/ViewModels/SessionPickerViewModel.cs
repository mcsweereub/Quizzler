using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Quizzler.Core.Questions;
using Quizzler.Core.Scheduling;
using Quizzler.Core.Study;

namespace Quizzler.App.ViewModels;

public sealed class KindOption(QuestionKind kind, Action changed) : ObservableObject
{
    public QuestionKind Kind { get; } = kind;
    public string Label { get; } = QuestionKinds.Label(kind);
    public bool IsExercise { get; } = QuestionKinds.IsExercise(kind);

    private bool _isChecked = true;
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value)) changed();
        }
    }

    private int _count;
    public int Count
    {
        get => _count;
        set
        {
            if (SetProperty(ref _count, value)) OnPropertyChanged(nameof(CountText));
        }
    }

    public string CountText => Count == 0 ? "none ready" : $"{Count} ready";
}

public sealed record StyleOption(AnswerStyle Style, string Label, string Hint);

/// <summary>One topic (content file) in the picker. Nothing ticked anywhere = every topic.</summary>
public sealed class TopicOption(string topic, Action changed) : ObservableObject
{
    public string Topic { get; } = topic;
    public string Name { get; } = TopicCatalog.Name(topic);

    private bool _isChecked;
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value)) changed();
        }
    }

    /// <summary>Sets the tick without telling the picker (the caller refreshes once).</summary>
    internal void SetQuietly(bool value)
    {
        _isChecked = value;
        OnPropertyChanged(nameof(IsChecked));
    }

    private string _countText = "";
    public string CountText { get => _countText; set => SetProperty(ref _countText, value); }
}

/// <summary>A broad category (e.g. "C# &amp; .NET") holding its topics. Its tick is all / none / some (null).</summary>
public sealed class TopicGroup : ObservableObject
{
    private readonly Action _changed;

    public TopicGroup(TopicCategory category, IEnumerable<string> topics, Action changed)
    {
        _changed = changed;
        Name = category.Name;
        Topics = [.. topics.Select(t => new TopicOption(t, OnTopicChanged))];
    }

    public string Name { get; }
    public IReadOnlyList<TopicOption> Topics { get; }

    public bool? IsChecked
    {
        get => Topics.All(t => t.IsChecked) ? true : Topics.Any(t => t.IsChecked) ? null : false;
        set
        {
            // Clicking a part-ticked box (null → the checkbox's next state) ticks all of it.
            var on = value != false;
            foreach (var t in Topics) t.SetQuietly(on);
            OnPropertyChanged();
            _changed();
        }
    }

    private bool _isExpanded;
    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }

    private string _countText = "";
    public string CountText { get => _countText; set => SetProperty(ref _countText, value); }

    internal void Notify() => OnPropertyChanged(nameof(IsChecked));

    private void OnTopicChanged()
    {
        OnPropertyChanged(nameof(IsChecked));
        _changed();
    }
}

/// <summary>What the picker starts: the filter, and whether it's practice (as many as wanted) or today's session.</summary>
public sealed record PickerChoice(SessionFilter Filter, bool Practice, bool Shuffle);

/// <summary>
/// "Choose what to study": today's session (spaced repetition) or practice (every question in the choice, no daily
/// limit), for some topics, answer style and question kinds, with live counts of what each choice would give.
/// </summary>
public sealed class SessionPickerViewModel : ObservableObject
{
    private readonly QuizService _service;
    private StyleOption _style;
    private int _available;
    private bool _refreshing;
    private bool _practice;
    private bool _shuffle;

    public SessionPickerViewModel(QuizService service, SessionFilter initial, Action<PickerChoice> start,
        bool practice = false, bool shuffle = false)
    {
        _service = service;
        _practice = practice;
        _shuffle = shuffle;
        Kinds = new ObservableCollection<KindOption>(QuestionKinds.All.Select(k => new KindOption(k, Refresh)));
        var topics = service.CountTopics().Select(t => t.Topic);
        Groups = [.. TopicCatalog.Group(topics).Select(g => new TopicGroup(g.Category, g.Topics, Refresh))];
        _style = Styles.First(s => s.Style == initial.Style);
        Apply(initial);

        StartCommand = new RelayCommand(() => { if (CanStart) start(new PickerChoice(CurrentFilter, Practice, Shuffle)); });
        SelectStyleCommand = new RelayCommand<StyleOption>(s => { if (s is not null) Style = s; });
        EverythingCommand = new RelayCommand(() => Apply(SessionFilter.Everything));
        MultipleChoiceCommand = new RelayCommand(() => Apply(new SessionFilter { Style = AnswerStyle.MultipleChoiceOnly }));
        TypedCommand = new RelayCommand(() => Apply(new SessionFilter { Style = AnswerStyle.TypedOnly }));
        CodingCommand = new RelayCommand(() => Apply(new SessionFilter { Kinds = Set(QuestionKinds.Exercises) }));
        TodayCommand = new RelayCommand(() => Practice = false);
        PracticeCommand = new RelayCommand(() => Practice = true);
        ClearTopicsCommand = new RelayCommand(() => SetTopics(null));
        ExpandAllCommand = new RelayCommand(() =>
        {
            var open = !Groups.All(g => g.IsExpanded);
            foreach (var g in Groups) g.IsExpanded = open;
        });
    }

    public IReadOnlyList<StyleOption> Styles { get; } =
    [
        new(AnswerStyle.Mixed, "As scheduled", "New and shaky questions as multiple choice, learned ones typed."),
        new(AnswerStyle.MultipleChoiceOnly, "Multiple choice only", "New questions, and ones at the multiple-choice stage."),
        new(AnswerStyle.TypedOnly, "Typed only", "Questions you've learned well enough to type. No new ones."),
    ];

    public ObservableCollection<KindOption> Kinds { get; }
    public IReadOnlyList<TopicGroup> Groups { get; }

    public RelayCommand StartCommand { get; }
    public RelayCommand<StyleOption> SelectStyleCommand { get; }
    public RelayCommand EverythingCommand { get; }
    public RelayCommand MultipleChoiceCommand { get; }
    public RelayCommand TypedCommand { get; }
    public RelayCommand CodingCommand { get; }
    public RelayCommand TodayCommand { get; }
    public RelayCommand PracticeCommand { get; }
    public RelayCommand ClearTopicsCommand { get; }
    public RelayCommand ExpandAllCommand { get; }

    /// <summary>Practice: every question in the choice, as many as wanted. Otherwise today's due reviews + new questions.</summary>
    public bool Practice
    {
        get => _practice;
        set
        {
            if (!SetProperty(ref _practice, value)) return;
            OnPropertyChanged(nameof(IsToday));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Intro));
            OnPropertyChanged(nameof(StartText));
            Refresh();
        }
    }

    public bool IsToday => !Practice;

    public bool Shuffle { get => _shuffle; set => SetProperty(ref _shuffle, value); }

    public string Title => Practice ? "Practise as much as you like" : "Today's study";

    public string Intro => Practice
        ? "Every question in the topics you pick, with no daily limit. Misses come back a few questions later, and answering " +
          "one before it's due never pushes its next review further out."
        : "Reviews that are due plus today's new questions. Questions you leave out stay due and wait for a session that includes them.";

    public string StartText => Practice ? "Start practising (Enter)" : "Start (Enter)";

    public string TopicsText
    {
        get
        {
            var all = Groups.Sum(g => g.Topics.Count);
            var picked = Groups.Sum(g => g.Topics.Count(t => t.IsChecked));
            return picked == 0 ? $"All {all} topics" : $"{picked} of {all} topics";
        }
    }

    public StyleOption Style
    {
        get => _style;
        set
        {
            if (SetProperty(ref _style, value)) Refresh();
        }
    }

    public int Available
    {
        get => _available;
        private set
        {
            if (!SetProperty(ref _available, value)) return;
            OnPropertyChanged(nameof(AvailableText));
            OnPropertyChanged(nameof(CanStart));
        }
    }

    public bool CanStart => Available > 0;

    public string AvailableText => Available switch
    {
        0 when Kinds.All(k => !k.IsChecked) => "Pick at least one question type.",
        0 => "Nothing is ready for this choice right now.",
        1 => "1 question ready",
        _ => $"{Available} questions ready",
    };

    public SessionFilter CurrentFilter
    {
        get
        {
            var chosen = Kinds.Where(k => k.IsChecked).Select(k => k.Kind).ToHashSet();
            // Nothing ticked must not mean "everything" (which is what an empty set means to the planner).
            if (chosen.Count == 0) chosen.Add((QuestionKind)(-1));
            var topics = Groups.SelectMany(g => g.Topics).Where(t => t.IsChecked).Select(t => t.Topic).ToHashSet();
            return new SessionFilter
            {
                Style = Style.Style,
                Kinds = chosen.Count == QuestionKinds.All.Count ? null : chosen,
                Topics = topics.Count == 0 ? null : topics,
            };
        }
    }

    public void Apply(SessionFilter filter)
    {
        _refreshing = true;
        foreach (var k in Kinds) k.IsChecked = filter.IncludesKind(k.Kind);
        Style = Styles.First(s => s.Style == filter.Style);
        _refreshing = false;
        SetTopics(filter.Topics);
    }

    private void SetTopics(IReadOnlySet<string>? topics)
    {
        foreach (var g in Groups)
        {
            foreach (var t in g.Topics) t.SetQuietly(topics?.Contains(t.Topic) == true);
            g.Notify();
            if (topics is not null && g.Topics.Any(t => t.IsChecked) && !g.Topics.All(t => t.IsChecked)) g.IsExpanded = true;
        }
        Refresh();
    }

    public void Refresh()
    {
        if (_refreshing) return;
        var style = Style.Style;
        var current = CurrentFilter;
        var topicFilter = current.Topics;
        var filters = Kinds.Select(k => new SessionFilter { Style = style, Kinds = new HashSet<QuestionKind> { k.Kind }, Topics = topicFilter });
        if (Practice)
        {
            for (var i = 0; i < Kinds.Count; i++) Kinds[i].Count = _service.PlanPractice(filters.ElementAt(i)).Items.Count;
            Available = _service.PlanPractice(current).Items.Count;
        }
        else
        {
            var plans = _service.PlanSessions(filters.Append(current));
            for (var i = 0; i < Kinds.Count; i++) Kinds[i].Count = plans[i].Items.Count;
            Available = plans[^1].Items.Count;
        }

        // Per-topic counts in the chosen kinds and style (the topic choice itself doesn't change them).
        var counts = _service.CountTopics(current).ToDictionary(t => t.Topic);
        foreach (var g in Groups)
        {
            int total = 0, due = 0, unseen = 0;
            foreach (var t in g.Topics)
            {
                var c = counts.GetValueOrDefault(t.Topic) ?? new TopicCounts(t.Topic, 0, 0, 0, 0);
                t.CountText = CountText(c.Total, c.Due, c.Unseen);
                total += c.Total; due += c.Due; unseen += c.Unseen;
            }
            g.CountText = CountText(total, due, unseen);
        }

        OnPropertyChanged(nameof(AvailableText));
        OnPropertyChanged(nameof(TopicsText));
    }

    private string CountText(int total, int due, int unseen)
    {
        if (Practice) return (total == 1 ? "1 question" : $"{total} questions") + (unseen > 0 ? $" · {unseen} new" : "");
        if (due == 0 && unseen == 0) return "nothing due";
        return string.Join(" · ", new[] { due > 0 ? $"{due} due" : null, unseen > 0 ? $"{unseen} unseen" : null }.Where(s => s is not null));
    }

    private static HashSet<QuestionKind> Set(IEnumerable<QuestionKind> kinds) => kinds.ToHashSet();
}
