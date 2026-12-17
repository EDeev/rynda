using System.Text;
using Net.Codecrete.QrCodeGenerator;

namespace Rynda.Api.Setup;

/* QR знаками терминала: в одной строке текста два ряда клеток. Цвета заданы явно - на тёмном и на светлом терминале код
   получается чёрным по белому, иначе камера его не прочтёт */
public static class QrText
{
    public static string Draw(string text)
    {
        var qr = QrCode.EncodeText(text, QrCode.Ecc.Low);
        const int border = 2;
        bool Dark(int x, int y) => x >= 0 && y >= 0 && x < qr.Size && y < qr.Size && qr.GetModule(x, y);
        var b = new StringBuilder();
        for (var y = -border; y < qr.Size + border; y += 2)
        {
            b.Append("\e[30;107m");
            for (var x = -border; x < qr.Size + border; x++)
                b.Append((Dark(x, y), Dark(x, y + 1)) switch { (true, true) => '█', (true, false) => '▀', (false, true) => '▄', _ => ' ' });
            b.Append("\e[0m\n");
        }
        return b.ToString();
    }
}
