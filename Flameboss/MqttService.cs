using System.Text.Json;
using MQTTnet;
namespace Flameboss;

public class MqttService
{
    private readonly IMqttClient _client;
    private readonly Configuration _config;
    private readonly ILogger<MqttService> _logger;
    public FlameBossStatus CurrentTemps { get; private set; } = new();
    // Serializes publishes so a poll that read before a stop can't publish its reading after the stop's zeros.
    private readonly SemaphoreSlim _publishLock = new(1, 1);

    public MqttService(Configuration config, ILogger<MqttService> logger)
    {
        _config = config;
        _logger = logger;
        var factory = new MQTTnet.MqttClientFactory();
        _client = factory.CreateMqttClient();

        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(config.MqttBroker ?? "localhost")
            .WithCredentials(config.MqttUsername, config.MqttPassword)
            .WithClientId("FlameBossMonitor")
            .WithCleanSession()
            .Build();

        _client.ConnectAsync(options).Wait();
        PublishHomeAssistantDiscovery();
    }

    /// <summary>Publishes a poll's reading, unless the cook it belongs to has been stopped (or replaced) since the read.</summary>
    public async Task UpdateAndPublish(FlameBossStatus temps, string cookId)
    {
        await _publishLock.WaitAsync();
        try
        {
            if (FlamebossData.CookId != cookId)
            {
                return;
            }
            CurrentTemps = temps;
            await PublishState(temps);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    /// <summary>Sets every sensor to 0 so Home Assistant doesn't keep showing the stopped cook's last reading.</summary>
    public async Task PublishCookStopped()
    {
        await _publishLock.WaitAsync();
        try
        {
            CurrentTemps = new FlameBossStatus { LastUpdate = DateTime.Now };
            await PublishState(CurrentTemps);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    private async Task PublishState(FlameBossStatus temps)
    {
        var topics = new[]
        {
            ("pit", temps.Pit),
            ("meat1", temps.Meat1),
            ("blower", temps.BlowerPercentage),
            ("set_temp", temps.SetTemperature),
        };

        foreach (var (name, value) in topics)
        {
            if (value != -1)
            {
                var applicationMessage = new MqttApplicationMessageBuilder()
                    .WithTopic($"homeassistant/sensor/flameboss_{name}/state")
                    .WithPayload(value.ToString())
                    .Build();
                await _client.PublishAsync(applicationMessage);
            }
        }
    }

    private async void PublishHomeAssistantDiscovery()
    {
        var device = new
        {
            identifiers = new[] { _config.DeviceName },
            name = _config.FriendlyName,
            manufacturer = "Flame Boss",
            model = "WiFi Controller"
        };

        //https://www.home-assistant.io/integrations/sensor/#device-class
        var sensors = new[]
        {
            ("pit", "Pit Temperature", "°F", "temperature"),
            ("meat1", "Meat 1 Probe", "°F", "temperature"),
            ("blower", "Blower", "%", null),
            ("set_temp", "Set Temp", "°F", "temperature")
        };

        foreach (var (id, name, unit, deviceClass) in sensors)
        {
            string configTopic = $"homeassistant/sensor/flameboss_{id}/config";
            var configPayload = new Dictionary<string, object>
            {
                ["name"] = $"{_config.FriendlyName} {name}",
                ["unique_id"] = $"flameboss_{id}",
                ["state_topic"] = $"homeassistant/sensor/flameboss_{id}/state",
                ["unit_of_measurement"] = unit,
                ["device"] = device
            };
            // Home Assistant rejects the whole discovery message for an empty or unknown device_class,
            // so the key is left out for sensors without one (Blower).
            if (deviceClass != null)
            {
                configPayload["device_class"] = deviceClass;
            }
            // Retained so Home Assistant rediscovers the sensors after its own or the broker's restart.
            var applicationMessage = new MqttApplicationMessageBuilder()
                .WithTopic(configTopic)
                .WithPayload(JsonSerializer.Serialize(configPayload))
                .WithRetainFlag()
                .Build();
            
            await _client.PublishAsync(applicationMessage);
        }
    }
}