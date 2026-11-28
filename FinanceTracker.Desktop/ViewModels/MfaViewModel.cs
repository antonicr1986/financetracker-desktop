using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FinanceTracker.Desktop.Domain;
using FinanceTracker.Desktop.Localization;
using FinanceTracker.Desktop.Services;

namespace FinanceTracker.Desktop.ViewModels;

/// <summary>
/// Activar o desactivar la verificacion en dos pasos. Activarla: la API
/// genera el secreto (QR y clave), se confirma con el primer codigo de la app
/// y llegan los codigos de recuperacion, que solo se ven esa vez.
/// </summary>
public partial class MfaViewModel : ObservableObject, IDisposable
{
    private readonly IMfaService mfa;
    private readonly Session session;
    private readonly Localizer localizer;
    private readonly IDialogService dialogs;
    private Func<string>? error;

    public MfaViewModel(IMfaService mfa, Session session, Localizer localizer, IDialogService dialogs)
    {
        this.mfa = mfa;
        this.session = session;
        this.localizer = localizer;
        this.dialogs = dialogs;
        localizer.Changed += OnLanguageChanged;
    }

    public bool IsEnabled => session.User?.MfaEnabled ?? false;

    public string Status => localizer.T(IsEnabled ? "mfa.statusOn" : "mfa.statusOff");

    public string ActionText => localizer.T(IsEnabled ? "mfa.disable" : "mfa.enable");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyPropertyChangedFor(nameof(IsSetup))]
    [NotifyPropertyChangedFor(nameof(IsDisabling))]
    [NotifyPropertyChangedFor(nameof(IsShowingCodes))]
    [NotifyPropertyChangedFor(nameof(ShowDevices))]
    [NotifyPropertyChangedFor(nameof(IsChangingPassword))]
    [NotifyPropertyChangedFor(nameof(ShowAction))]
    [NotifyPropertyChangedFor(nameof(ShowMfaUnavailable))]
    [NotifyPropertyChangedFor(nameof(ShowSignOutEverywhere))]
    [NotifyPropertyChangedFor(nameof(ShowDemoSignOutNotice))]
    private MfaStep step = MfaStep.Idle;

    /// <summary>"Olvidar todos los dispositivos": solo con el MFA activo y sin otro paso abierto.</summary>
    public bool ShowDevices => IsIdle && IsEnabled;

    [ObservableProperty]
    private string devicesMessage = "";

    public bool IsIdle => Step == MfaStep.Idle;
    public bool IsSetup => Step == MfaStep.Setup;
    public bool IsDisabling => Step == MfaStep.Disable;
    public bool IsShowingCodes => Step == MfaStep.Codes;
    public bool IsChangingPassword => Step == MfaStep.ChangePassword;

    /// <summary>Si la cuenta tiene contraseña propia (no Google ni demo).</summary>
    public bool HasPassword => session.User?.HasPassword != false;

    /// <summary>
    /// "Activar" solo con contraseña propia; "Desactivar" siempre que este
    /// activo (una cuenta vinculada a Google despues puede tenerlo).
    /// </summary>
    public bool ShowAction => IsIdle && (IsEnabled || HasPassword);

    public bool ShowMfaUnavailable => IsIdle && !IsEnabled && !HasPassword;

    /// <summary>
    /// La cuenta demo es compartida: la API no deja cerrar sus sesiones (403
    /// demo_account), asi que no se ofrece el boton y se explica por que.
    /// </summary>
    public bool IsDemo => string.Equals(session.User?.Email, LoginViewModel.DemoEmail, StringComparison.OrdinalIgnoreCase);

    public bool ShowSignOutEverywhere => IsIdle && !IsDemo;

    public bool ShowDemoSignOutNotice => IsIdle && IsDemo;

    public string PasswordDescription =>
        localizer.T(HasPassword ? "password.description" : "apiError.password_not_available");

    // Las PasswordBox no admiten binding: las rellena el code-behind.
    public string CurrentPassword { get; set; } = "";
    public string NewPassword { get; set; } = "";
    public string PasswordConfirmation { get; set; } = "";

    [ObservableProperty]
    private string passwordMessage = "";

    /// <summary>Hay que vaciar las PasswordBox (se cancelo o se guardo).</summary>
    public event EventHandler? PasswordFormCleared;

    /// <summary>Enlace otpauth:// que la ventana pinta como QR.</summary>
    [ObservableProperty]
    private string? otpAuthUri;

    /// <summary>Clave en grupos de 4, por si no se puede escanear el QR.</summary>
    [ObservableProperty]
    private string secret = "";

    [ObservableProperty]
    private string code = "";

    [ObservableProperty]
    private string recoveryCodes = "";

    [ObservableProperty]
    private string errorMessage = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisableCommand))]
    [NotifyCanExecuteChangedFor(nameof(ForgetDevicesCommand))]
    [NotifyCanExecuteChangedFor(nameof(SignOutEverywhereCommand))]
    [NotifyCanExecuteChangedFor(nameof(ChangePasswordCommand))]
    private bool isBusy;

    /// <summary>401: la sesion ha caducado. La aplicacion vuelve al login.</summary>
    public event EventHandler? SessionExpired;

    /// <summary>Se han cerrado todas las sesiones, tambien esta: vuelta al login.</summary>
    public event EventHandler? SignedOut;

    private bool CanAct() => !IsBusy;

    /// <summary>El boton principal: activar o desactivar segun el estado.</summary>
    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task StartAsync()
    {
        if (IsEnabled)
        {
            Code = "";
            SetError(null);
            Step = MfaStep.Disable;
            return;
        }

        await RunAsync(async () =>
        {
            var setup = await mfa.SetupMfaAsync();
            OtpAuthUri = setup.OtpAuthUri;
            Secret = string.Join(" ", setup.Secret.Chunk(4).Select(group => new string(group)));
            Code = "";
            Step = MfaStep.Setup;
        });
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task ConfirmAsync()
    {
        if (Code.Trim().Length != 6) return;

        await RunAsync(async () =>
        {
            var result = await mfa.ConfirmMfaAsync(Code.Trim());
            session.SetMfaEnabled(true);
            RecoveryCodes = string.Join(Environment.NewLine, result.RecoveryCodes);
            ClearSetup();
            Step = MfaStep.Codes;
            RefreshStatus();
        });
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task DisableAsync()
    {
        if (Code.Trim().Length != 6) return;

        await RunAsync(async () =>
        {
            await mfa.DisableMfaAsync(Code.Trim());
            session.SetMfaEnabled(false);
            BackToIdle();
            RefreshStatus();
        });
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task ForgetDevicesAsync()
    {
        await RunAsync(async () =>
        {
            await mfa.ForgetDevicesAsync();
            DevicesMessage = localizer.T("mfa.devicesForgotten");
        });
    }

    /// <summary>
    /// "Cerrar sesion en todos los dispositivos", previa confirmacion. Los demas
    /// equipos reciben un 401 en su siguiente peticion y vuelven al login.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task SignOutEverywhereAsync()
    {
        var confirmed = dialogs.Confirm(localizer.T("security.signOutEverywhere"),
            localizer.T("security.signOutEverywhereConfirm"), localizer.T("security.signOutEverywhere"));
        if (!confirmed) return;

        await RunAsync(async () =>
        {
            await mfa.RevokeSessionsAsync();
            session.Clear();
            SignedOut?.Invoke(this, EventArgs.Empty);
        });
    }

    [RelayCommand]
    private void StartChangePassword()
    {
        BackToIdle();
        Step = MfaStep.ChangePassword;
    }

    /// <summary>
    /// Cambiar la contraseña. La API cierra la sesion en los demas equipos y
    /// devuelve un token nuevo, que se guarda para seguir dentro en este.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task ChangePasswordAsync()
    {
        // Las mismas comprobaciones que el registro, antes de llamar a la API.
        var problem = CurrentPassword.Length == 0 ? "apiError.invalid_current_password"
            : NewPassword.Length < RegistrationForm.MinPasswordLength ? "errors.passwordTooShort"
            : NewPassword != PasswordConfirmation ? "errors.passwordsDontMatch"
            : null;

        if (problem is not null)
        {
            string key = problem;
            SetError(() => localizer.T(key));
            return;
        }

        await RunAsync(async () =>
        {
            var login = await mfa.ChangePasswordAsync(CurrentPassword, NewPassword);
            session.Start(login);
            BackToIdle();
            PasswordMessage = localizer.T("password.changed");
        });
    }

    /// <summary>Cancelar, o "ya los he guardado" tras ver los codigos.</summary>
    [RelayCommand]
    private void BackToIdle()
    {
        ClearSetup();
        RecoveryCodes = "";
        Code = "";
        DevicesMessage = "";
        PasswordMessage = "";
        CurrentPassword = "";
        NewPassword = "";
        PasswordConfirmation = "";
        PasswordFormCleared?.Invoke(this, EventArgs.Empty);
        SetError(null);
        Step = MfaStep.Idle;
    }

    private void ClearSetup()
    {
        OtpAuthUri = null;
        Secret = "";
        Code = "";
    }

    private async Task RunAsync(Func<Task> action)
    {
        SetError(null);
        IsBusy = true;
        try
        {
            await action();
        }
        catch (ApiException e) when (e.Code == ApiException.SessionExpired)
        {
            session.Clear();
            SessionExpired?.Invoke(this, EventArgs.Empty);
        }
        catch (ApiException e) when (e.Code is ApiException.MfaAlreadyEnabled or ApiException.MfaNotEnabled)
        {
            // La sesion se guardo antes de un cambio hecho en otro dispositivo.
            session.SetMfaEnabled(e.Code == ApiException.MfaAlreadyEnabled);
            BackToIdle();
            RefreshStatus();
        }
        catch (ApiException e)
        {
            SetError(() => localizer.ApiError(e.Code));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RefreshStatus()
    {
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(ShowDevices));
        OnPropertyChanged(nameof(ShowAction));
        OnPropertyChanged(nameof(ShowMfaUnavailable));
        OnPropertyChanged(nameof(PasswordDescription));
    }

    private void SetError(Func<string>? text)
    {
        error = text;
        ErrorMessage = text?.Invoke() ?? "";
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        SetError(error);
        RefreshStatus();
    }

    public void Dispose() => localizer.Changed -= OnLanguageChanged;
}

public enum MfaStep
{
    Idle,
    Setup,
    Disable,
    Codes,
    ChangePassword,
}
