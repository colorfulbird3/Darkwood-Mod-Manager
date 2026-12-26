using Dmm;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {

        var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        if(args.Length==3){Stress.Run(args);app.Shutdown();return;}
        string root=Path.Combine(Path.GetTempPath(),"dmm-smoke-"+Guid.NewGuid().ToString("N"));
        string home=Path.Combine(root,"home"),game=Path.Combine(root,"game");
        ZipFile.ExtractToDirectory(args.Single(),game);
        Directory.CreateDirectory(Path.Combine(game,"BepInEx","plugins"));
        Directory.CreateDirectory(Path.Combine(game,"BepInEx","config"));
        File.WriteAllText(Path.Combine(game,"Darkwood.exe"),"offline test");
        var m=new Manager(home);
        m.Configure(game,Directory.CreateDirectory(Path.Combine(root,"saves")).FullName,true);
        m.Adopt("Smoke");
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance;
        foreach(var lang in new[]{"zh-CN","en"})
        {
            File.WriteAllText(Path.Combine(home,"language.txt"),lang);
            var window=new MainWindow(home);
            object Call(string name,params object[] values)=>typeof(MainWindow).GetMethod(name,flags).Invoke(window,values);
            if(!window.AllowDrop)throw new Exception("drop disabled");
            object Drop(params string[] paths)=>Call("DropSource",new DataObject(DataFormats.FileDrop,paths));
            if(!Equals(Drop(args[0]),args[0])||!Equals(Drop(game),game)||Drop(args[0],game)!=null||
                Drop(Path.Combine(game,"Darkwood.exe"))!=null) throw new Exception("File drop filter");
            foreach(string page in new[]{"home","market","settings","doctor"})
            {
                Call("ShowPage",page);
                var view=(FrameworkElement)window.Content;
                view.Measure(new Size(980,650));view.Arrange(new Rect(0,0,980,650));view.UpdateLayout();
                var labels=Children(view).OfType<Button>().Select(x=>x.Content?.ToString()).ToArray();
                if(page=="home"&&!labels.Contains(lang=="en"?"Compare playsets":"联机对比"))throw new Exception("Missing tools");
                if(page=="market"&&!labels.Contains(lang=="en"?"Downloads":"下载管理"))throw new Exception("Missing downloads");
            }
            for(int i=0;i<55;i++)Call("LogDownload","Test "+i,"install",i%2==0,false,0,new[]{"demo@1"});
            var history=(Array)Call("ReadDownloads");
            if(history.Length!=50||!history.GetValue(0).ToString().Contains("Test 54"))throw new Exception("history");
            Console.WriteLine(lang+" PASS offline WPF layout, file drop enabled, history retention and order");
            window.Close();
        }
        app.Shutdown();
    }

    static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        foreach(var item in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return item;
            foreach(var child in Children(item))yield return child;
        }
    }
}
