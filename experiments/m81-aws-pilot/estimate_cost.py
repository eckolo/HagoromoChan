"""Offline arithmetic over published Tokyo unit prices, no cloud requests."""
import json
from decimal import Decimal
from pathlib import Path
j=json.loads(Path(__file__).with_name("pricing.json").read_text(),parse_float=Decimal)
p=j["unit_prices"];q=j["quantities"];m=Decimal(1000000)
for arch in ("arm","x86"):
    lines={
        "API HTTP":p["http_api_per_million"]*q["http_api_requests"]/m,
        "Lambda requests":p["lambda_request_per_million"]*q["lambda_requests"]/m,
        "Lambda compute":p[f"lambda_{arch}_gb_second"]*q["lambda_requests"]*q["lambda_memory_gb"]*q["lambda_seconds_per_request"],
        "DDB write":p["dynamodb_write_per_million"]*q["dynamodb_write_units"]/m,
        "DDB read":p["dynamodb_read_per_million"]*q["dynamodb_read_units"]/m,
        "DDB storage":p["dynamodb_storage_gb_month"]*q["dynamodb_storage_gb_month"],
        "CW ingest":p["cloudwatch_log_ingest_gb"]*q["log_ingest_gb"],
        "CW archive":p["cloudwatch_log_archive_gb_month"]*q["log_archive_gb_month"],
        "internet egress":p["internet_egress_gb"]*q["internet_egress_gb"]
    }
    subtotal=sum(lines.values(),Decimal(0))
    staging=p["s3_standard_gb_month"]*q["s3_staging_gb_month"]+p["s3_put_per_request"]*q["s3_put_requests"]+p["s3_get_per_request"]*q["s3_get_requests"]
    total=subtotal+staging
    print(arch,*(f"{key}=USD {value:.6f}" for key,value in lines.items()),sep="\n")
    print(f"Core service subtotal USD {subtotal:.6f}; S3 staging USD {staging:.6f}; total USD {total:.6f}; optional 1 alarm USD {total+p['standard_alarm_month']*q['optional_alarm_months']:.6f}")
