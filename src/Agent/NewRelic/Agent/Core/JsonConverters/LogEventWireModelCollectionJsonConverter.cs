// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System;
using System.Collections.Generic;
using NewRelic.Agent.Core.WireModels;
using Newtonsoft.Json;

namespace NewRelic.Agent.Core.JsonConverters;

public class LogEventWireModelCollectionJsonConverter : JsonConverter<LogEventWireModelCollection>
{
    private const string Common = "common";
    private const string Attributes = "attributes";
    private const string EntityName = "entity.name";
    private const string EntityGuid = "entity.guid";
    private const string Hostname = "hostname";
    private const string Logs = "logs";
    private const string TimeStamp = "timestamp";
    private const string Message = "message";
    private const string Level = "level";
    private const string SpanId = "span.id";
    private const string TraceId = "trace.id";
    private const string ErrorStack = "error.stack";
    private const string ErrorMessage = "error.message";
    private const string ErrorClass = "error.class";
    private const string Context = "context";
    private const string EventName = "event.name";
    private const string LabelPrefix = "tags.";

    private static readonly Dictionary<string, object> NoContextData = new();

    // Context data keys that collide with these standard log attributes are dropped when the prefix is off.
    private static readonly HashSet<string> ReservedAttributeNames = new(StringComparer.Ordinal)
    {
        Message, Level, TimeStamp, TraceId, SpanId, EntityGuid, EntityName, Hostname,
        ErrorStack, ErrorMessage, ErrorClass,
        "host.displayName", "thread.name", "thread.id", "logger.name", "logger.fqcn"
    };

    public override LogEventWireModelCollection ReadJson(JsonReader reader, Type objectType, LogEventWireModelCollection existingValue, bool hasExistingValue, JsonSerializer serializer)
    {
        throw new NotImplementedException();
    }

    public override void WriteJson(JsonWriter jsonWriter, LogEventWireModelCollection value, JsonSerializer serializer)
    {
        WriteJsonImpl(jsonWriter, value);
    }

    private static void WriteJsonImpl(JsonWriter jsonWriter, LogEventWireModelCollection value)
    {
        jsonWriter.WriteStartObject();

        jsonWriter.WritePropertyName(Common);
        jsonWriter.WriteStartObject();
        jsonWriter.WritePropertyName(Attributes);
        jsonWriter.WriteStartObject();
        jsonWriter.WritePropertyName(EntityName);
        jsonWriter.WriteValue(value.EntityName);
        jsonWriter.WritePropertyName(EntityGuid);
        jsonWriter.WriteValue(value.EntityGuid);
        jsonWriter.WritePropertyName(Hostname);
        jsonWriter.WriteValue(value.Hostname);

        if (value.Labels != null)
        {
            foreach (var label in value.Labels)
            {
                jsonWriter.WritePropertyName(LabelPrefix + label.Type);
                jsonWriter.WriteValue(label.Value);
            }
        }

        jsonWriter.WriteEndObject();
        jsonWriter.WriteEndObject();

        jsonWriter.WritePropertyName(Logs);
        jsonWriter.WriteStartArray();
        var prefixContextData = value.PrefixContextData;
        for (int i = 0; i < value.LoggingEvents.Count; i++)
        {
            var logEvent = value.LoggingEvents[i];
            jsonWriter.WriteStartObject();
            jsonWriter.WritePropertyName(TimeStamp);
            jsonWriter.WriteValue(logEvent.TimeStamp);

            if (!string.IsNullOrEmpty(logEvent.Message))
            {
                jsonWriter.WritePropertyName(Message);
                jsonWriter.WriteValue(logEvent.Message);
            }

            jsonWriter.WritePropertyName(Level);
            jsonWriter.WriteValue(logEvent.Level);

            if (!string.IsNullOrWhiteSpace(logEvent.ErrorStack))
            {
                jsonWriter.WritePropertyName(ErrorStack);
                jsonWriter.WriteValue(logEvent.ErrorStack);
            }

            if (!string.IsNullOrWhiteSpace(logEvent.ErrorMessage))
            {
                jsonWriter.WritePropertyName(ErrorMessage);
                jsonWriter.WriteValue(logEvent.ErrorMessage);
            }

            if (!string.IsNullOrWhiteSpace(logEvent.ErrorClass))
            {
                jsonWriter.WritePropertyName(ErrorClass);
                jsonWriter.WriteValue(logEvent.ErrorClass);
            }

            if (!string.IsNullOrWhiteSpace(logEvent.SpanId))
            {
                jsonWriter.WritePropertyName(SpanId);
                jsonWriter.WriteValue(logEvent.SpanId);
            }

            if (!string.IsNullOrWhiteSpace(logEvent.TraceId))
            {
                jsonWriter.WritePropertyName(TraceId);
                jsonWriter.WriteValue(logEvent.TraceId);
            }

            var hasEventName = !string.IsNullOrWhiteSpace(logEvent.EventName);
            if (hasEventName || logEvent.ContextData?.Count > 0)
            {
                var attributesStarted = false;

                if (hasEventName)
                {
                    jsonWriter.WritePropertyName(Attributes);
                    jsonWriter.WriteStartObject();
                    attributesStarted = true;

                    jsonWriter.WritePropertyName(EventName);
                    jsonWriter.WriteValue(logEvent.EventName);
                }

                foreach (var item in logEvent.ContextData ?? NoContextData)
                {
                    // "event.name" is only reserved on a log that carries an event name, so a user's own "event.name" context key is otherwise still forwarded
                    if (!prefixContextData && (ReservedAttributeNames.Contains(item.Key) || (hasEventName && item.Key == EventName)))
                    {
                        continue;
                    }

                    if (!attributesStarted)
                    {
                        jsonWriter.WritePropertyName(Attributes);
                        jsonWriter.WriteStartObject();
                        attributesStarted = true;
                    }

                    jsonWriter.WritePropertyName(prefixContextData ? Context + "." + item.Key : item.Key);
                    try
                    {
                        // SerializeObject returns valid JSON text (a quoted/escaped string
                        // for strings, an object/array for complex values), so it is safe to
                        // write raw into the stream.
                        var contextValueJson = JsonConvert.SerializeObject(item.Value);
                        jsonWriter.WriteRawValue(contextValueJson);
                    }
                    catch
                    {
                        // The value's object graph can't be serialized (e.g. a self-referencing
                        // type such as an ASP.NET Core Endpoint). Fall back to a string
                        // representation, but write it with WriteValue so it is correctly quoted
                        // and escaped. Writing it raw would emit an unquoted token and corrupt the
                        // entire log_event_data payload, causing the whole batch to be rejected.
                        string fallbackValue;
                        try
                        {
                            fallbackValue = item.Value?.ToString();
                        }
                        catch
                        {
                            // If even ToString() throws, fall back to the type name.
                            fallbackValue = item.Value?.GetType().ToString();
                        }
                        jsonWriter.WriteValue(fallbackValue);
                    }
                }

                if (attributesStarted)
                {
                    jsonWriter.WriteEndObject();
                }
            }

            jsonWriter.WriteEndObject();
        }

        jsonWriter.WriteEndArray();
        jsonWriter.WriteEndObject();
    }
}