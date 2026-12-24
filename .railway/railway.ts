// Job Radar on Railway, as code (docs/RAILWAY.md). `railway config plan` shows what this would
// change in the linked environment; `railway config apply` makes it so. The same file serves
// `production` and `staging`: nothing below differs between them, the references resolve per
// environment.
//
// No secrets here. The variables in `ignore` are set once by scripts/railway-bootstrap.sh (or by
// hand in Railway) and this file leaves them alone; every other variable on these services is
// owned by this file, so one added by hand in Railway shows up in the plan as a removal.
//
// Deploys: the ai-factory deploys a named commit (staging, smoke tests, production, health,
// rollback). Railway's IaC creates a GitHub service with an automatic-deploy trigger on the
// default branch and has no switch for it yet, so the bootstrap asks for one click per service
// to turn it off (docs/runbooks/railway.md, "Setting it up (once)", step 7).
import { database, defineRailway, github, project, service } from "railway/iac";

const repo = "DanielDziubecki/job-radar";

// Npgsql takes key=value pairs, not the postgres:// URL in DATABASE_URL; Railway resolves the
// ${{postgres.…}} references when the service starts, over the private network.
const connectionString =
  "Host=${{postgres.PGHOST}};Port=${{postgres.PGPORT}};Username=${{postgres.PGUSER}};" +
  "Password=${{postgres.PGPASSWORD}};Database=${{postgres.PGDATABASE}}";

// The digest's 👍/👎 links point at the API's own public domain in each environment.
const feedbackBaseUrl = "https://${{api.RAILWAY_PUBLIC_DOMAIN}}/digest/feedback";

export default defineRailway(() => {
  // The pgvector image, equal to docker-compose.yml and tests/…/Support/PostgresImage.cs (#114).
  // The database helper keeps the existing resource (name, DATABASE_URL output, volume mount path);
  // only the image changes. It takes no variables, so PGDATA cannot be pinned here:
  // docs/runbooks/railway.md "Postgres image cutover" checks the new image's data directory before any apply.
  const db = database("postgres", "postgres", {
    image: "pgvector/pgvector:0.8.1-pg17",
    output: "DATABASE_URL",
    defaultMountPath: "/var/lib/postgresql/data",
  });

  // worker first: its pre-deploy command applies the migrations before the new code runs on them
  const worker = service("worker", {
    source: github(repo),
    build: { builder: "DOCKERFILE", dockerfilePath: "src/JobRadar.Worker/Dockerfile" },
    preDeploy: "dotnet JobRadar.Worker.dll migrate",
    replicas: 1,
    env: {
      ConnectionStrings__JobRadar: { value: connectionString },
      Digest__FeedbackBaseUrl: { value: feedbackBaseUrl },
    },
  });

  // the only public service; Railway switches traffic to a new deployment once /health answers 200
  const api = service("api", {
    source: github(repo),
    build: { builder: "DOCKERFILE", dockerfilePath: "src/JobRadar.Api/Dockerfile" },
    healthcheck: "/health",
    healthcheckTimeout: 120,
    replicas: 1,
    env: {
      ConnectionStrings__JobRadar: { value: connectionString },
      Digest__FeedbackBaseUrl: { value: feedbackBaseUrl },
      // /Ask reads the same OpenRouter key the worker uses, resolved per environment from the
      // worker's secret; no key value is in this file (docs/RAILWAY.md, "/Ask on the api").
      Llm__ApiKey: { value: "${{worker.Llm__ApiKey}}" },
    },
  });

  return project("job-radar", {
    variables: {
      managed: true,
      ignore: [
        "RAILWAY_*",
        // secrets, typed into Railway by the bootstrap and never written here
        "worker/Llm__ApiKey",
        "Digest__LinkSigningKey",
        // the API's Google sign-in (owner, client id and secret) and proxy networks, set per environment in Railway
        // before the API deploys (docs/RAILWAY.md); the API refuses to start without the Auth settings
        "Auth__*",
        "ForwardedHeaders__*",
        // optional, set in Railway when wanted (.env.example)
        "Telemetry__*",
        "worker/Profile__Path",
        // LLM models, limits and the cost-project declarations (docs/RAILWAY.md, "Cost approval")
        "worker/Llm__Steps__*",
        "worker/Llm__Embeddings__*",
        "worker/Llm__Limits__*",
        "worker/CostProjection__*",
        "worker/Extraction__MaxAttempts",
        "worker/Extraction__MaxUsdPerRun",
        "worker/Ranking__MaxAttempts",
        "worker/Ranking__PrefilterTopN",
        "worker/Ranking__Cascade__*",
        // the api's /Ask market models, embedding model and limits, set by hand in Railway
        // (docs/RAILWAY.md, "/Ask on the api"); the embedding model must equal the worker's
        "api/Llm__Steps__MarketClassify__Model",
        "api/Llm__Steps__MarketFilters__Model",
        "api/Llm__Steps__MarketRerank__Model",
        "api/Llm__Steps__MarketAnswer__Model",
        "api/Llm__Steps__SourceFilter__Model",
        // the api's application helper model; must equal the worker's (docs/RAILWAY.md, "Cost approval")
        "api/Llm__Steps__ApplicationHelper__Model",
        // the /sources board setup and its test read (src/JobRadar.Api/Sources/BoardSetupFlow.cs),
        // set by hand in Railway (docs/RAILWAY.md, "/Ask on the api")
        "api/Llm__Steps__BoardSetup__Model",
        "api/Llm__Steps__Extraction__Model",
        "api/Llm__Steps__CriteriaJudge__Model",
        "api/Llm__Embeddings__Model",
        "api/Llm__Limits__*",
        // prompt pins, labels and the Langfuse prompt API base, set by hand in Railway (docs/RAILWAY.md, "Prompts")
        "worker/Prompts__*",
        // set by hand in staging only, never in production (docs/RAILWAY.md, "Private data")
        "PrivateData__*",
        // the Fixture folder and switch for staging rehearsals (docs/runbooks/railway.md, "Staging rehearsal"); staging only
        "worker/Ingestion__Sources__fixture__*",
      ],
    },
    resources: [db, worker, api],
  });
});
