namespace Emily.Services.Agent;

public interface IPromptBuilder
{
    string BuildSystemPrompt(PromptContext context);
}
