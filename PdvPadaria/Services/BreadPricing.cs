using System;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;

namespace PdvPadaria.Services
{
    internal sealed class BreadPricing
    {
        private sealed class Faixa
        {
            [JsonProperty("ate")] public int Ate { get; set; }
            [JsonProperty("qtd")] public int Qtd { get; set; }
        }

        private readonly Faixa[] _faixas;
        public bool UsaFaixas => _faixas.Length > 0;

        public BreadPricing(string? json)
        {
            var faixas = string.IsNullOrWhiteSpace(json) ? Array.Empty<Faixa>()
                : JsonConvert.DeserializeObject<Faixa[]>(json!);
            if (faixas == null || faixas.Any(f => f == null || f.Ate <= 0 || f.Qtd <= 0))
                throw new JsonSerializationException("Faixas de pão inválidas.");
            _faixas = faixas.OrderBy(f => f.Ate).Reverse().ToArray();
        }

        public static string Dinheiro(int centavos) =>
            "R$ " + (centavos / 100m).ToString("N2", CultureInfo.GetCultureInfo("pt-BR"));

        public static string Resumo(int quantidade, int centavos) =>
            (quantidade == 1 ? "1 pão" : $"{quantidade} pães") + " · " + Dinheiro(centavos);

        // A prévia e a confirmação devem usar os mesmos centavos e a mesma quantidade.
        public string? Calcular(string texto, int preco, bool porQuantidade, out int quantidade, out int centavos)
        {
            quantidade = centavos = 0;
            if (preco <= 0) return "Preço do pão indisponível. Confira o cadastro.";
            texto = texto.Trim();
            if (porQuantidade)
            {
                if (UsaFaixas) return "Informe o valor conforme as faixas da loja.";
                if (!int.TryParse(texto, NumberStyles.None, CultureInfo.InvariantCulture, out int unidades)
                    || unidades <= 0 || unidades > int.MaxValue / preco)
                    return "Digite uma quantidade inteira de pães maior que zero.";
                quantidade = unidades;
                centavos = unidades * preco;
                return null;
            }

            // O teclado numérico do caixa pode enviar ponto em vez de vírgula.
            if (!texto.Contains(",")) texto = texto.Replace('.', ',');
            if (texto.StartsWith(",")) texto = "0" + texto;
            if (!MoneyInput.TentarLerCentavos(texto, out int total) || total <= 0)
                return "Digite um valor maior que zero com até duas casas decimais.";
            if (!UsaFaixas && total % preco != 0)
                return $"Use múltiplos de {Dinheiro(preco)} ou informe a quantidade.";

            // Nas promoções da loja, aplicar a maior faixa possível e depois as menores.
            long paes = 0;
            int restante = total;
            foreach (var faixa in _faixas)
            {
                paes += (long)(restante / faixa.Ate) * faixa.Qtd;
                restante %= faixa.Ate;
            }
            paes += restante / preco;
            if (paes <= 0 || paes > int.MaxValue) return "Confira o valor e as faixas de preço da loja.";
            quantidade = (int)paes;
            centavos = total;
            return null;
        }
    }
}
