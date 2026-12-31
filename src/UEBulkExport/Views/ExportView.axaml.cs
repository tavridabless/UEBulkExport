using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using UEBulkExport.Gui.ViewModels;

namespace UEBulkExport.Gui.Views;

public sealed partial class ExportView : UserControl
{
    private ExportViewModel? _viewModel;

    public ExportView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
                _viewModel.FocusFieldRequested -= FocusField;
            }
            _viewModel = DataContext as ExportViewModel;
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
                _viewModel.FocusFieldRequested += FocusField;
            }
        };
    }

    private void FocusField(ExportField field)
    {
        if (field == ExportField.Mappings) MappingsSection.IsExpanded = true;
        if (field is ExportField.Include or ExportField.Exclude or ExportField.Tools)
        {
            AdvancedSection.IsExpanded = true;
            if (field == ExportField.Tools) ToolsSection.IsExpanded = true;
            else FiltersSection.IsExpanded = true;
        }
        Control input = field switch
        {
            ExportField.Result => ExportModeBox,
            ExportField.Output => OutputPathBox,
            ExportField.Engine => EngineBox,
            ExportField.Aes => AesBox,
            ExportField.Mappings => MappingsBox,
            ExportField.Include => IncludeRegexBox,
            ExportField.Exclude => ExcludeRegexBox,
            ExportField.Tools => ToolsSection,
            _ => SourcePathBox
        };
        Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(input) is null || !input.IsEffectivelyVisible) return;
            input.BringIntoView();
            input.Focus();
        }, DispatcherPriority.Background);
    }

    /// <summary>Show the outcome or newly applied selection on the long export form.</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is null) return;

        switch (e.PropertyName)
        {
            case nameof(ExportViewModel.ShowSelectionCard) when _viewModel.ShowSelectionCard:
                Dispatcher.UIThread.Post(() => SelectionCard.BringIntoView(), DispatcherPriority.Background);
                break;
            case nameof(ExportViewModel.HasOutcome) when _viewModel.HasOutcome:
                Control target = _viewModel.HasError ? _viewModel.FailureStep switch
                {
                    WorkflowStep.Source => SourceFailureLabel,
                    WorkflowStep.Review => ReviewFailureLabel,
                    _ => OutcomeCard
                } : OutcomeCard;
                Dispatcher.UIThread.Post(() => target.BringIntoView(), DispatcherPriority.Background);
                break;
        }
    }
}
