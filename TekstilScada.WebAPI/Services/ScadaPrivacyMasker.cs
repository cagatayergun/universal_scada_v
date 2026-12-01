using System.Text.RegularExpressions;

namespace TekstilScada.WebAPI.Services
{
    public class ScadaPrivacyMasker
    {
        private readonly Dictionary<string, string> _realToAlias = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _aliasToReal = new(StringComparer.OrdinalIgnoreCase);

        public string MaskMachineName(int machineId, string? realName)
        {
            string alias = $"M_{machineId}";
            if (!string.IsNullOrWhiteSpace(realName))
            {
                _realToAlias[realName.Trim()] = alias;
                _aliasToReal[alias] = realName.Trim();
            }
            return alias;
        }

        public string MaskOutgoingText(string text)
        {
            string masked = text;
            foreach (var kv in _realToAlias.OrderByDescending(x => x.Key.Length))
            {
                masked = Regex.Replace(masked, Regex.Escape(kv.Key), kv.Value, RegexOptions.IgnoreCase);
            }
            return masked;
        }

        public string UnmaskIncomingText(string text)
        {
            string unmasked = text;
            foreach (var kv in _aliasToReal.OrderByDescending(x => x.Key.Length))
            {
                unmasked = Regex.Replace(unmasked, $@"\b{Regex.Escape(kv.Key)}\b", kv.Value);
            }
            return unmasked;
        }
    }
}