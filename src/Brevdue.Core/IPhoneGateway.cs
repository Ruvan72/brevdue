using Brevdue.Core.Ancs;
using Brevdue.Core.Map;

namespace Brevdue.Core;

/// <summary>The phone is no longer paired with the PC.</summary>
public sealed class PhoneNotFoundException() : IOException("The phone is not paired.");

/// <summary>The PC has no Bluetooth adapter.</summary>
public sealed class BluetoothMissingException() : IOException("This PC has no Bluetooth adapter.");

/// <summary>Bluetooth is switched off on the PC.</summary>
public sealed class BluetoothOffException() : IOException("Bluetooth is switched off on this PC.");

/// <summary>The phone is paired but does not answer: out of range, switched off, or its Bluetooth is off.</summary>
public sealed class PhoneOutOfReachException() : IOException("The phone does not answer.");

/// <summary>The phone is in reach but does not share its messages or contacts with this PC.</summary>
public sealed class PhoneAccessException() : IOException("The phone does not offer this service to the PC.");

/// <summary>Another program, typically Phone Link, holds the connection.</summary>
public sealed class PhoneBusyException(Exception? inner = null) : IOException("Another program is using the connection.", inner);

/// <summary>Access to one phone, independent of the Bluetooth implementation.</summary>
public interface IPhoneGateway
{
    /// <summary>Raised when a phone reports a change in its messages. Phones share the service, so it can be about another phone.</summary>
    event Action<MapEvent>? MessagesChanged;

    Task<Stream> OpenMessagesAsync(CancellationToken ct);
    Task<Stream> OpenContactsAsync(CancellationToken ct);
    Task StartNotificationServerAsync();

    /// <summary>Reports what an iPhone shows as notifications, starting with those it shows already. Runs until the connection is lost.</summary>
    Task WatchNotificationsAsync(Action listening, Action<PhoneNotification> onNotification, CancellationToken ct);

    /// <summary>Reports the phone's battery level in percent, and again as it changes. Runs until the connection is lost, and fails if the phone does not tell.</summary>
    Task WatchBatteryAsync(Action<int> onLevel, CancellationToken ct);
}
