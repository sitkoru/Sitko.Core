using System.Collections;
using System.Globalization;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Google.Protobuf.WellKnownTypes;
using Serilog.Core;
using Serilog.Events;

namespace Sitko.Core.Grpc.Server
{
    internal sealed class ProtobufDestructuringPolicy : IDestructuringPolicy
    {
        private const string Mask = "[REDACTED]";
        private const int VisiblePrefix = 5;
        private const int VisibleSuffix = 3;
        private const int MinimumHidden = 8;
        private const int MaximumDepth = 10;
        private const int MaximumValues = 1024;
        private static readonly ScalarValue Redacted = new(Mask);

        public bool TryDestructure(object value, ILogEventPropertyValueFactory propertyValueFactory,
            out LogEventPropertyValue result)
        {
            if (value is not IMessage message)
            {
                result = null!;
                return false;
            }

            try
            {
                var remainingValues = MaximumValues;
                result = CaptureValue(message, 0, ref remainingValues);
            }
            catch (Exception)
            {
                // Falling back to Serilog's default capture could log the original message.
                result = Redacted;
            }

            return true;
        }

        private static LogEventPropertyValue CaptureValue(object? value, int depth, ref int remainingValues)
        {
            if (--remainingValues < 0)
            {
                throw new InvalidOperationException("Protobuf log value limit exceeded.");
            }

            return value switch
            {
                Any or Struct or Value or ListValue or ByteString => Redacted,
                IMessage message when depth < MaximumDepth => CaptureMessage(message, depth, ref remainingValues),
                IDictionary map => CaptureMap(map, depth, ref remainingValues),
                IList list => CaptureList(list, depth, ref remainingValues),
                null or string or bool or int or uint or long or ulong or float or double => new ScalarValue(value),
                System.Enum enumValue => new ScalarValue(enumValue.ToString()),
                _ => Redacted,
            };
        }

        private static StructureValue CaptureMessage(IMessage message, int depth, ref int remainingValues)
        {
            var descriptor = message.Descriptor;
            var properties = new List<LogEventProperty>();
            foreach (var field in descriptor.Fields.InFieldNumberOrder())
            {
                var accessor = field.Accessor;
                if (field.HasPresence && !accessor.HasValue(message))
                {
                    continue;
                }

                var options = field.GetOptions();
                var value = options switch
                {
                    { DebugRedact: true } => Redacted,
                    _ when options?.GetExtension(LoggingOptionsExtensions.LogPartialMask) == true =>
                        field is { FieldType: FieldType.String, IsRepeated: false }
                            ? MaskEdges(accessor.GetValue(message))
                            : Redacted,
                    _ => CaptureValue(accessor.GetValue(message), depth + 1, ref remainingValues),
                };
                properties.Add(new LogEventProperty(field.PropertyName, value));
            }

            return new StructureValue(properties, descriptor.Name);
        }

        private static DictionaryValue CaptureMap(IDictionary map, int depth, ref int remainingValues)
        {
            var entries = new List<KeyValuePair<ScalarValue, LogEventPropertyValue>>();
            foreach (DictionaryEntry item in map)
            {
                var key = new ScalarValue(item.Key);
                var value = CaptureValue(item.Value, depth, ref remainingValues);
                entries.Add(new KeyValuePair<ScalarValue, LogEventPropertyValue>(key, value));
            }

            return new DictionaryValue(entries);
        }

        private static SequenceValue CaptureList(IList list, int depth, ref int remainingValues)
        {
            var items = new List<LogEventPropertyValue>();
            foreach (var item in list)
            {
                items.Add(CaptureValue(item, depth, ref remainingValues));
            }

            return new SequenceValue(items);
        }

        private static ScalarValue MaskEdges(object? value)
        {
            if (value is not string text || text.Length < VisiblePrefix + VisibleSuffix + MinimumHidden)
            {
                return Redacted;
            }

            var offsets = StringInfo.ParseCombiningCharacters(text);
            return offsets.Length >= VisiblePrefix + VisibleSuffix + MinimumHidden
                ? new ScalarValue(string.Concat(text.AsSpan(0, offsets[VisiblePrefix]), Mask,
                    text.AsSpan(offsets[^VisibleSuffix])))
                : Redacted;
        }
    }
}
