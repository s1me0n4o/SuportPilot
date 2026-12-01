"""Repo paths the harness reads. Everything is resolved from this file, so the CLIs work from any directory."""

from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
EVALS_DIR = REPO_ROOT / "python" / "evals"
CASES_DIR = EVALS_DIR / "cases"
CALIBRATION_FILE = EVALS_DIR / "calibration" / "min_similarity.json"
POLICIES_DIR = REPO_ROOT / "data" / "policies"
SEED_FILE = REPO_ROOT / "src" / "Marketplace" / "SeedData" / "marketplace.json"
APPSETTINGS = REPO_ROOT / "src" / "AgentWorker" / "appsettings.json"
RETRIEVAL_OPTIONS = REPO_ROOT / "src" / "AgentWorker" / "Retrieval" / "RetrievalOptions.cs"
AGENT_TICKET_ANSWERER = REPO_ROOT / "src" / "AgentWorker" / "Answering" / "AgentTicketAnswerer.cs"
AGENT_TOOLS = REPO_ROOT / "src" / "AgentWorker" / "Agent" / "AgentTools.cs"
