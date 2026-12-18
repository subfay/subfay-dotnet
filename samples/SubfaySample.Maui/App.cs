namespace SubfaySample;

public class App : Application
{
    public App(SampleFlows flows)
    {
        MainPage = new NavigationPage(new HomePage(flows));
    }
}
