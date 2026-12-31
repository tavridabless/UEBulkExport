using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using UEBulkExport.Gui.ViewModels;

namespace UEBulkExport.Gui.Views;

public sealed partial class MigrateView : UserControl
{
    private MigrateViewModel? _viewModel;

    public MigrateView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
                _viewModel.FocusFieldRequested -= FocusField;
            }
            _viewModel = DataContext as MigrateViewModel;
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
                _viewModel.FocusFieldRequested += FocusField;
            }
        };
    }

    private void FocusField(MigrateField field)
    {
        Control input = field switch
        {
            MigrateField.Project => ProjectPathBox,
            MigrateField.Destination => DestinationBox,
            MigrateField.Editor => EditorBox,
            MigrateField.Mappings => MappingsBox,
            MigrateField.UModel => UModelBox,
            MigrateField.Plan => RunStepCard,
            _ => SourcePathBox
        };
        Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(input) is null || !input.IsEffectivelyVisible) return;
            input.BringIntoView();
            input.Focus();
        }, DispatcherPriority.Background);
    }

    /// <summary>The outcome lands below the form, so bring it into view when it appears.</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is null) return;

        switch (e.PropertyName)
        {
            case nameof(MigrateViewModel.HasPreflight) when _viewModel.HasPreflight:
                var card = _viewModel.FirstBlockingStep switch
                {
                    WorkflowStep.Source => SourceStepCard,
                    WorkflowStep.Review => TargetStepCard,
                    WorkflowStep.Run => RunStepCard,
                    _ => PreflightCard
                };
                Dispatcher.UIThread.Post(() => card.BringIntoView(), DispatcherPriority.Background);
                break;
            case nameof(MigrateViewModel.HasOutcome) when _viewModel.HasOutcome:
                Control target = _viewModel.SourceFailureText.Length > 0 ? SourceStepCard
                    : _viewModel.ToolsFailureText.Length > 0 ? RunStepCard : OutcomeCard;
                Dispatcher.UIThread.Post(() => target.BringIntoView(), DispatcherPriority.Background);
                break;
        }
    }
}
