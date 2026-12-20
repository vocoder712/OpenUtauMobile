using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using Avalonia;
using Avalonia.Styling;
using OpenUtau.Api;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services;
using ReactiveUI;

namespace OpenUtauMobile.ViewModels;

/// <summary>语言标签及其可选音素器。</summary>
public sealed record PhonemizerLanguageItem(string Label, IReadOnlyList<PhonemizerPickerItem> Items);

/// <summary>直接从工厂元数据读取列表文案。</summary>
public sealed class PhonemizerPickerItem(PhonemizerFactory factory, bool isCurrent)
{
    public PhonemizerFactory Factory { get; } = factory;
    public bool IsCurrent { get; } = isCurrent;
    public string? Tag => Factory.tag;
    public string? Name => Factory.name;
    public string? Author => Factory.author;
    public bool HasTag => !string.IsNullOrWhiteSpace(Tag);
    public bool HasName => !string.IsNullOrWhiteSpace(Name);
    public bool HasAuthor => !string.IsNullOrWhiteSpace(Author);
    public string? AccessibleName => HasTag ? Tag : HasName ? Name : Author;
}

/// <summary>轨道与音符共享的音素选择弹窗。</summary>
public sealed class PhonemizerPickerViewModel : PopupViewModelBase, IDisposable
{
    private PhonemizerLanguageItem? currentGroup;
    public IReadOnlyList<PhonemizerLanguageItem> Groups { get; }
    public PhonemizerLanguageItem? CurrentGroup
    {
        get => currentGroup;
        set => this.RaiseAndSetIfChanged(ref currentGroup, value);
    }
    public bool AllowTrackDefault { get; }
    public bool HasNoFactories => Groups.Count == 0;
    public string TrackDefaultLabel { get; }
    public ReactiveCommand<PhonemizerFactory, Unit> SelectPhonemizerCommand { get; }
    public ReactiveCommand<Unit, Unit> UseTrackDefaultCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelCommand { get; }

    public PhonemizerPickerViewModel() : this(new()) { }

    public PhonemizerPickerViewModel(PhonemizerPickerRequest request)
    {
        AllowTrackDefault = request.AllowTrackDefault;
        TrackDefaultLabel = request.TrackDefaultLabel ?? L.S("NoteProperties.TrackDefault");
        CancelCommand = ReactiveCommand.Create(RequestBack);
        UseTrackDefaultCommand = ReactiveCommand.Create(() =>
        {
            if (AllowTrackDefault) RaiseClose(new PhonemizerPickerResult(null));
        });
        SelectPhonemizerCommand = ReactiveCommand.Create<PhonemizerFactory>(factory =>
            RaiseClose(new PhonemizerPickerResult(factory)));
        PhonemizerFactory[] factories = AllowTrackDefault
            ? NotePhonemizerResolver.GetSelectableFactories() : PhonemizerFactory.GetAll();
        PhonemizerFactory? current = request.AllowTrackDefault
            ? NotePhonemizerResolver.Resolve(request.CurrentName)
            : PhonemizerFactory.Get(request.CurrentName ?? string.Empty);
        Groups = [.. factories
            .GroupBy(factory => factory.language ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new PhonemizerLanguageItem(LanguageLabel(group.Key),
                [.. group.OrderBy(factory => factory.name)
                    .Select(factory => new PhonemizerPickerItem(factory, factory == current))]))];
        CurrentGroup = Groups.FirstOrDefault(group => group.Items.Any(item => item.IsCurrent))
            ?? Groups.FirstOrDefault();
    }

    /// <summary>保留 General 和未收录的注册语言名。</summary>
    private static string LanguageLabel(string language)
    {
        if (string.IsNullOrEmpty(language) || language.Equals("General", StringComparison.OrdinalIgnoreCase))
            return "General";
        string key = $"Picker.Phonemizer.Language.{language.ToUpperInvariant()}";
        return Application.Current!.TryGetResource(key, ThemeVariant.Default, out object? resource) &&
            resource is string label ? label : language;
    }

    public override void RequestBack() => RaiseClose(null);

    public void Dispose()
    {
        SelectPhonemizerCommand.Dispose();
        CancelCommand.Dispose();
        UseTrackDefaultCommand.Dispose();
    }
}
