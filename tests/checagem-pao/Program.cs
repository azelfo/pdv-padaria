using System;
using System.Globalization;
using Newtonsoft.Json;
using PdvPadaria.Services;

internal static class Program
{
    private static int verificacoes;

    private static void Exigir(bool ok, string caso)
    {
        if (!ok) throw new Exception(caso);
        verificacoes++;
    }

    private static void Main()
    {
        var linear = new BreadPricing("[]");
        foreach (string cultura in new[] { "pt-BR", "en-US" })
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultura);
            for (int i = 1; i <= 501; i++)
            {
                string valor = BreadPricing.Dinheiro(i * 50);
                Exigir(linear.Calcular(valor, 50, false, out int qtd, out int total) == null
                    && qtd == i && total == i * 50, "Por valor " + valor);
                Exigir(linear.Calcular(i.ToString(), 50, true, out qtd, out total) == null
                    && qtd == i && total == i * 50, "Por quantidade " + i);
            }
            Exigir(BreadPricing.Resumo(1, 50) == "1 pão · R$ 0,50", "Singular");
            Exigir(BreadPricing.Resumo(3, 150) == "3 pães · R$ 1,50", "Ímpar");
            foreach (string entrada in new[] { "0,50", ",50", ".5", "0.50", "R$ 0,50" })
                Exigir(linear.Calcular(entrada, 50, false, out int qtd, out int total) == null
                    && qtd == 1 && total == 50, "Teclado " + entrada);
            foreach (string entrada in new[] { "1,20", "R$ 1,20", "0,01", "0,49", "0,51", "1,99" })
                Exigir(linear.Calcular(entrada, 50, false, out int qtd, out int total)?.Contains("R$ 0,50") == true
                    && qtd == 0 && total == 0, "Sem truncar " + entrada);
            foreach (string entrada in new[] { "", "-1", "0", "0,00", "1e4", "1,499", "1.499", "1.5.0", "NaN", "2147483648" })
                Exigir(linear.Calcular(entrada, 50, false, out _, out _) != null, "Valor inválido " + entrada);
            foreach (string entrada in new[] { "", "0", "-1", "1,0", "2.5", "42949673" })
                Exigir(linear.Calcular(entrada, 50, true, out _, out _) != null, "Quantidade inválida " + entrada);
        }

        var semConfig = new BreadPricing(null);
        Exigir(semConfig.Calcular("2,25", 75, false, out int un, out int centavos) == null && un == 3 && centavos == 225,
            "Preço do cadastro sem faixas");
        Exigir(semConfig.Calcular("1", 0, false, out _, out _) != null, "Preço ausente");
        var oferta = new BreadPricing(@"[{""ate"":200,""qtd"":5},{""ate"":100,""qtd"":2}]");
        Exigir(oferta.UsaFaixas && oferta.Calcular("5,50", 50, false, out un, out centavos) == null
            && un == 13 && centavos == 550, "Duas faixas e uma unidade avulsa");
        Exigir(oferta.Calcular("3", 50, true, out _, out _) != null, "Quantidade ambígua em uma promoção");
        Exigir(oferta.Calcular("0,25", 50, false, out _, out _) != null, "Zero pães");
        foreach (string invalida in new[] { "incompleto", "null", "[null]", @"[{""ate"":0,""qtd"":2}]" })
        {
            try { new BreadPricing(invalida); throw new Exception("Faixa inválida aceita " + invalida); }
            catch (JsonException) { verificacoes++; }
        }
        Console.WriteLine($"{verificacoes} verificações de pão passaram, sem acesso ao PDV, banco ou rede.");
    }
}
