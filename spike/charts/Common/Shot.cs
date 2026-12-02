using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Spike;

/* Снимок окна в PNG самим приложением: на GNOME под Wayland снимать экран со стороны мы ещё не умеем,
   а сравнивать варианты графиков надо глазами. С ключом --shot <файл> окно снимает себя и закрывается. */
public static class Shot
{
    public static void Attach(Window w, string[] args)
    {
        var sw = Stopwatch.StartNew();
        w.Opened += async (_, _) =>
        {
            Console.WriteLine($"окно открыто за {sw.ElapsedMilliseconds} мс");
            var i = Array.IndexOf(args, "--shot");
            if (i < 0 || i + 1 >= args.Length) return;
            try
            {
                await Task.Delay(2500);   // анимации графиков и подгрузка шрифтов
                var size = new PixelSize((int)w.Bounds.Width, (int)w.Bounds.Height);
                using var bmp = new RenderTargetBitmap(size, new Vector(96, 96));
                bmp.Render(w);
                bmp.Save(args[i + 1]);
                Console.WriteLine($"снимок: {args[i + 1]}");
            }
            catch (Exception e)
            {
                /* Исключение в async-обработчике события иначе пропадает молча — а без снимка сравнивать нечего */
                Console.WriteLine($"снимок не получился: {e}");
            }
            Dispatcher.UIThread.Post(w.Close);
        };
    }
}
