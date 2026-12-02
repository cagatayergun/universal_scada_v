using System.Text.RegularExpressions;

namespace TekstilScada.WebAPI.Services
{
    public class ScadaPrivacyMasker
    {
        private readonly Dictionary<string, string> _realToAlias = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _aliasToReal = new(StringComparer.OrdinalIgnoreCase);
        private int _nextAutoId = 1;

        /// <summary>
        /// Makine adını tutarlı bir takma ada (örn: M_1) dönüştürür.
        /// Aynı gerçek makine adı tekrar geldiğinde her zaman aynı takma adı döndürür.
        /// </summary>
        public string MaskMachineName(int? machineId, string? realName)
        {
            string cleanName = (realName ?? "").Trim();

            // 1. Daha önce bu makine adına bir takma ad verildiyse aynısını döndür
            if (!string.IsNullOrEmpty(cleanName) && _realToAlias.TryGetValue(cleanName, out var existingAlias))
            {
                return existingAlias;
            }

            // 2. Geçerli bir MachineId varsa M_{id} kullan, yoksa çakışmayan otomatik sıra numarası üret
            string candidateAlias;
            if (machineId.HasValue && machineId.Value > 0)
            {
                candidateAlias = $"M_{machineId.Value}";
                // Eğer bu alias başka bir makineye atanmışsa güvenli yeni ID bul
                while (_aliasToReal.TryGetValue(candidateAlias, out var mappedReal) &&
                       !string.Equals(mappedReal, cleanName, StringComparison.OrdinalIgnoreCase))
                {
                    candidateAlias = $"M_{1000 + (_nextAutoId++)}";
                }
            }
            else
            {
                do
                {
                    candidateAlias = $"M_{_nextAutoId++}";
                } while (_aliasToReal.ContainsKey(candidateAlias));
            }

            if (!string.IsNullOrEmpty(cleanName))
            {
                _realToAlias[cleanName] = candidateAlias;
                _aliasToReal[candidateAlias] = cleanName;
            }

            return candidateAlias;
        }

        /// <summary>
        /// Geçmiş mesajlarda geçen gerçek makine isimlerini dışarı çıkmadan önce maskeler.
        /// </summary>
        public string MaskOutgoingText(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || _realToAlias.Count == 0)
                return text;

            string masked = text;
            foreach (var kv in _realToAlias.OrderByDescending(x => x.Key.Length))
            {
                masked = Regex.Replace(masked, Regex.Escape(kv.Key), kv.Value, RegexOptions.IgnoreCase);
            }
            return masked;
        }

        /// <summary>
        /// Modelden gelen yanıttaki (hem metin hem JSON içindeki) M_1 gibi takma adları gerçek makine isimlerine çevirir.
        /// </summary>
        public string UnmaskIncomingText(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || _aliasToReal.Count == 0)
                return text;

            string unmasked = text;
            // M_12 ile M_1 karışmaması için uzun olan anahtardan başla
            foreach (var kv in _aliasToReal.OrderByDescending(x => x.Key.Length))
            {
                unmasked = Regex.Replace(unmasked, $@"\b{Regex.Escape(kv.Key)}\b", kv.Value);
            }
            return unmasked;
        }
    }
}